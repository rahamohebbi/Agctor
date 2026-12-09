using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgctorSDK.Core.Ollama;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Scenarios;
using Microsoft.Extensions.Options;

namespace AgctorSDK.Host.Services.Stage3DWorkflow;

public sealed class SceneStage3DScenario(
    IScenarioCatalog catalog,
    ISceneMemoryStore memory,
    IAgentRunStore runs,
    IOptionsMonitor<Stage3DOptions> options,
    IGraphBridge? graphBridge = null)
{
    public const string ScenarioId = "scene-stage-3d";
    public const string WorkflowName = "scene-stage-3d";

    public static readonly IReadOnlyDictionary<string, string> RoleMailboxes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["director"] = SceneStage3DRoles.Director,
            ["3d-director"] = SceneStage3DRoles.Director,
            ["architect"] = SceneStage3DRoles.Architect,
            ["set-architect"] = SceneStage3DRoles.Architect,
            ["blocking"] = SceneStage3DRoles.Blocking,
            ["spatial-blocking"] = SceneStage3DRoles.Blocking,
            ["cinematographer"] = SceneStage3DRoles.Cinematographer,
            ["camera"] = SceneStage3DRoles.Cinematographer,
            ["render"] = SceneStage3DRoles.Render,
            ["stage-render"] = SceneStage3DRoles.Render,
            ["vision-critic"] = SceneStage3DRoles.VisionCritic,
            ["3d-vision-critic"] = SceneStage3DRoles.VisionCritic,
            ["memory"] = SceneStage3DRoles.Memory,
            ["scene-memory"] = SceneStage3DRoles.Memory
        };

    public static bool IsStage3DFlow(ScenarioFlowDocument flow) =>
        flow.Nodes.Any(n =>
            n.Type.Equals("AgentLoop", StringComparison.OrdinalIgnoreCase) &&
            n.Config is { ValueKind: JsonValueKind.Object } cfg &&
            cfg.TryGetProperty("workflow", out var wf) &&
            wf.ValueKind == JsonValueKind.String &&
            string.Equals(wf.GetString(), WorkflowName, StringComparison.OrdinalIgnoreCase));

    public static string? MailboxFor(ScenarioFlowNode node)
    {
        if (!node.Type.Equals("AgentLoop", StringComparison.OrdinalIgnoreCase)) return null;
        if (node.Config is not { ValueKind: JsonValueKind.Object } c) return null;
        if (!c.TryGetProperty("workflow", out var wf) || wf.ValueKind != JsonValueKind.String ||
            !string.Equals(wf.GetString(), WorkflowName, StringComparison.OrdinalIgnoreCase))
            return null;
        if (!c.TryGetProperty("role", out var r) || r.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(r.GetString()))
            return SceneStage3DRoles.Director;
        return RoleMailboxes.TryGetValue(r.GetString()!.Trim(), out var mailbox) ? mailbox : null;
    }

    public static string? Validate(ScenarioFlowDocument flow)
    {
        if (!IsStage3DFlow(flow)) return null;
        var input = flow.Nodes.FirstOrDefault(n => n.Type == "ChatInput");
        var output = flow.Nodes.FirstOrDefault(n => n.Type == "Output");
        if (input == null || output == null)
            return "3D Stage flow needs ChatInput and Output.";

        var agentLoops = flow.Nodes.Where(n => n.Type.Equals("AgentLoop", StringComparison.OrdinalIgnoreCase)).ToArray();
        var directors = agentLoops.Where(n => MailboxFor(n) == SceneStage3DRoles.Director).ToArray();
        if (directors.Length != 1)
            return "3D Stage flow needs exactly one 3D Director AgentLoop.";

        var hub = directors[0];
        foreach (var node in agentLoops)
        {
            if (MailboxFor(node) == null)
                return $"3D Stage AgentLoop '{node.Id}' has an unknown role.";
        }

        if (!flow.Edges.Any(e => e.FromNodeId == input.Id && e.ToNodeId == hub.Id) ||
            !flow.Edges.Any(e => e.FromNodeId == hub.Id && e.ToNodeId == output.Id))
            return "3D Stage edges must connect ChatInput → 3D Director → Output.";

        foreach (var spec in agentLoops.Where(n => n.Id != hub.Id))
        {
            if (!flow.Edges.Any(e => e.FromNodeId == hub.Id && e.ToNodeId == spec.Id) ||
                !flow.Edges.Any(e => e.FromNodeId == spec.Id && e.ToNodeId == hub.Id))
                return $"3D Specialist '{spec.Label ?? spec.Id}' needs 3D Director ↔ specialist edges.";
        }

        return null;
    }

    public async Task<AgentRun> StartAsync(StartStage3DRun input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.RequestId) || input.RequestId.Length > 128)
            throw new ArgumentException("Provide a valid requestId (up to 128 characters).");
        bool hasAnnotations = input.Annotations is { ValueKind: JsonValueKind.Object };
        bool hasRefs = input.ReferenceImages is { Count: > 0 };
        if (string.IsNullOrWhiteSpace(input.Prompt) && !hasAnnotations && !hasRefs)
            throw new ArgumentException("Provide a prompt, reference image, or 3D viewport annotation.");
        if (input.Prompt?.Length > 12000)
            throw new ArgumentException("Prompt must be at most 12,000 characters.");

        // Honor an explicit film length in the prompt (e.g. 30s in three 10s shots) so CompileStage is not the 10s default.
        var filmSec = SceneShotDuration.ResolveFilm(input.Prompt);
        if (input.AutoDuration && input.DurationSeconds is not > 0 && filmSec is > 0)
        {
            input = input with { DurationSeconds = filmSec, AutoDuration = false };
        }

        var scenario = catalog.Get(ScenarioId);
        var model = !string.IsNullOrWhiteSpace(input.Model)
            ? input.Model!.Trim()
            : scenario?.ModelDefaults.Generation ?? OllamaRuntimeConfiguration.GetDefaultModel();

        int maxIter = Math.Clamp(input.MaxAutoIterations <= 0 ? options.CurrentValue.MaxAutoIterations : input.MaxAutoIterations, 1, 3);
        var storyName = Regex.Replace((input.Prompt ?? "3D Stage").Trim(), @"\s+", " ");
        if (storyName.Length > 80) storyName = storyName[..80];
        if (string.IsNullOrWhiteSpace(storyName)) storyName = "3D Stage";

        string workspaceId = input.WorkspaceId?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(workspaceId) && !string.IsNullOrWhiteSpace(input.ProjectId) && !string.IsNullOrWhiteSpace(input.StoryId))
        {
            var connected = await memory.ConnectAsync(storyName, new("cynelo", input.ProjectId!, input.StoryId!), null, ct);
            workspaceId = connected.Id;
        }
        else if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            await memory.GetAsync(workspaceId, ct);
        }

        var state = new SceneStage3DState
        {
            Input = input,
            Model = model,
            StoryName = storyName,
            StoryId = input.StoryId,
            ProjectId = input.ProjectId,
            MaxAutoIterations = maxIter,
            CurrentStageId = input.ExistingStageId
        };

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            input.RequestId,
            workspaceId,
            input.Prompt,
            input.ExistingStageId,
            input.DurationSeconds,
            input.AspectRatio,
            maxIter
        })));

        var run = new AgentRun
        {
            RequestId = input.RequestId,
            RequestHash = Convert.ToHexString(hashBytes),
            ScenarioId = ScenarioId,
            Workflow = WorkflowName,
            WorkspaceId = string.IsNullOrWhiteSpace(workspaceId) ? "pending-" + input.RequestId : workspaceId,
            Status = "queued",
            Phase = "initialize",
            Summary = "3D Director queued 3D Stage agents.",
            PeerRunId = input.PeerVideoRunId,
            PeerScenarioId = string.IsNullOrWhiteSpace(input.PeerVideoRunId) ? null : "scene-video-chain",
            State = JsonSerializer.SerializeToElement(state, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        };

        var created = await runs.CreateAsync(run, ct);

        // If started in response to / linked with a Video Graph run, record the cross-graph consultation link!
        if (graphBridge != null && !string.IsNullOrWhiteSpace(input.PeerVideoRunId))
        {
            var peer = await runs.GetAsync(input.PeerVideoRunId!, ct);
            if (peer != null)
            {
                await graphBridge.SendAsync(new GraphBridgeEnvelope(
                    Id: Guid.NewGuid().ToString("N"),
                    FromRunId: peer.Id,
                    FromScenarioId: peer.ScenarioId,
                    FromDirector: SceneVideoRoles.Director,
                    ToRunId: created.Id,
                    ToScenarioId: ScenarioId,
                    ToDirector: SceneStage3DRoles.Director,
                    WorkspaceId: created.WorkspaceId,
                    Kind: "consultation",
                    Intent: "solve-3d-staging",
                    ShotId: input.ShotId,
                    StageId: input.ExistingStageId,
                    StageRevision: null,
                    CapturedPassAssetIds: null,
                    Summary: $"Requested 3D spatial blocking & camera solve for '{storyName}'.",
                    SentAt: DateTimeOffset.UtcNow), ct);
            }
        }

        return created;
    }
}
