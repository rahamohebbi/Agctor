using System.Text.Json;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.Scenarios;
using AgctorSDK.Host.Services.Stage3DWorkflow;
using AgctorSDK.Host.Services.VideoWorkflow;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace AgctorSDK.Host.Controllers;

[ApiController]
public sealed class AgentRunsController(
    SceneVideoScenario scenario,
    IAgentRunStore runs,
    ISceneVideoRenderer renderer,
    ISceneVideoStoryGateway stories,
    IScenarioCatalog catalog,
    SceneStage3DScenario? stage3dScenario = null,
    IGraphBridge? graphBridge = null,
    IOptionsMonitor<SceneVideoOptions>? videoOptions = null,
    IOptions<ScenePromptRuntimeOptions>? promptOptions = null) : ControllerBase
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    public sealed record ReplyRequest(long Revision, string QuestionId, string? Choice, string? Text);
    public sealed record InterveneRequest(string? Note = null);
    public sealed record BridgeSendRequest(
        string ToRunId,
        string Kind = "handoff",
        string Intent = "stage-verified",
        string? ShotId = null,
        string? StageId = null,
        int? StageRevision = null,
        IReadOnlyList<string>? CapturedPassAssetIds = null,
        string Summary = "");

    /// <summary>
    /// Live graph: conversation-flow skeleton only; observed activity remaps onto those nodes.
    /// <see cref="Flow"/> is the sole definition surface (edit canvas) — never a second observed topology.
    /// </summary>
    /// <param name="Layouts">Canonical-id positions from flow.ui.nodeLayouts for Agctor/Cynelo live renderers.</param>
    public sealed record GraphResponse(
        IReadOnlyList<AgentGraphNode> Nodes,
        IReadOnlyList<AgentGraphEdge> Edges,
        IReadOnlyList<AgentActiveCall>? ActiveCalls,
        ScenarioFlowDocument? Flow,
        Dictionary<string, ScenarioFlowNodeLayout>? Layouts);

    [HttpGet("api/agent-runs/retake-capabilities")]
    public IActionResult RetakeCapabilities() => Ok(new { creatorDirection = true });

    [HttpPost("api/scenarios/{scenarioId}/runs")]
    public Task<IActionResult> Start(string scenarioId, [FromBody] JsonElement requestBody, CancellationToken ct) => Guard(async () =>
    {
        if (string.Equals(scenarioId, SceneStage3DScenario.ScenarioId, StringComparison.OrdinalIgnoreCase))
        {
            if (stage3dScenario == null) throw new InvalidOperationException("3D Stage scenario service is not configured.");
            var req3d = requestBody.Deserialize<StartStage3DRun>(WebJson)
                ?? throw new ArgumentException("Invalid 3D Stage run payload.");
            var run3d = await stage3dScenario.StartAsync(req3d, ct);
            return Accepted($"/api/agent-runs/{run3d.Id}", run3d);
        }

        var reqVideo = requestBody.Deserialize<StartSceneVideoRun>(WebJson)
            ?? throw new ArgumentException("Invalid scene-video run payload.");
        var run = await scenario.StartAsync(scenarioId, reqVideo, ct);
        return Accepted($"/api/agent-runs/{run.Id}", run);
    });

    [HttpPost("api/stage3d-runs")]
    public Task<IActionResult> StartStage3D(StartStage3DRun request, CancellationToken ct) => Guard(async () =>
    {
        if (stage3dScenario == null) throw new InvalidOperationException("3D Stage scenario service is not configured.");
        var run = await stage3dScenario.StartAsync(request, ct);
        return Accepted($"/api/agent-runs/{run.Id}", run);
    });
    [HttpGet("api/agent-runs")]
    public async Task<IActionResult> List([FromQuery] string? scenarioId, CancellationToken ct) => Ok(await runs.ListAsync(scenarioId, ct));
    [HttpGet("api/agent-runs/connection")]
    public IActionResult Connection() => Ok(new { rendererConfigured = renderer.IsConfigured });
    [HttpGet("api/agent-runs/stories")]
    public Task<IActionResult> Stories(CancellationToken ct) => Guard(async () => Ok(await stories.ListAsync(ct)));
    [HttpGet("api/agent-runs/{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken ct)
    {
        if (await runs.GetAsync(id, ct) is not { } run) return NotFound();
        if (run.ScenarioId != "scene-video-chain" || run.Phase != "plan-review" || run.IsTerminal)
            return Ok(run);

        // Advertise this host's capability even for a pause saved by an older worker.
        // Never stamp the durable run or imply that the previous attempt used this timer.
        var options = videoOptions?.CurrentValue ?? new SceneVideoOptions();
        var limits = ScenePlanDeadline.Budgets(options.PlanCheckTimeoutSeconds, promptOptions?.Value ?? new());
        var view = JsonSerializer.SerializeToNode(run, WebJson)!.AsObject();
        view["sceneCheckTiming"] = new System.Text.Json.Nodes.JsonObject
        {
            ["adaptive"] = options.WorkerEnabled,
            ["windowSeconds"] = limits.Window,
            ["callSeconds"] = limits.Call,
            ["checkpointLimitSeconds"] = limits.Ceiling
        };
        return Ok(view);
    }
    [HttpGet("api/agent-runs/{id}/events")]
    public async Task<IActionResult> Events(string id, [FromQuery] long after, CancellationToken ct) =>
        await runs.GetAsync(id, ct) == null ? NotFound() : Ok(await runs.EventsAsync(id, Math.Max(0, after), ct));
    [HttpGet("api/agent-runs/{id}/graph")]
    public async Task<IActionResult> Graph(string id, CancellationToken ct)
    {
        var run = await runs.GetAsync(id, ct);
        if (run == null) return NotFound();
        var observed = await runs.GraphAsync(id, ct);
        var flow = catalog.Get(run.ScenarioId)?.Flow;
        var projection = ScenarioFlowGraphProjector.Project(flow);
        if (projection == null)
            return Ok(new GraphResponse(observed.Nodes, observed.Edges, observed.ActiveCalls, flow, null));

        var composed = ScenarioFlowGraphProjector.Compose(projection, observed);
        var layouts = projection.Layouts.ToDictionary(
            kv => kv.Key,
            kv => new ScenarioFlowNodeLayout { X = kv.Value.X, Y = kv.Value.Y },
            StringComparer.Ordinal);
        return Ok(new GraphResponse(composed.Nodes, composed.Edges, composed.ActiveCalls, projection.Flow, layouts));
    }

    public sealed record GraphLayoutsRequest(Dictionary<string, ScenarioFlowNodeLayout>? Layouts);

    /// <summary>
    /// Persist live-graph card positions into the scenario's flow.ui.nodeLayouts (Edit-flow source of truth).
    /// Body keys are canonical live ids (Director, Video rendering, …); stored under flow node ids.
    /// </summary>
    [HttpPut("api/agent-runs/{id}/graph/layouts")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> PutGraphLayouts(string id, [FromBody] GraphLayoutsRequest? body, CancellationToken ct)
    {
        var run = await runs.GetAsync(id, ct);
        if (run == null) return NotFound();
        if (body?.Layouts == null || body.Layouts.Count == 0)
            return BadRequest(new { error = "layouts are required." });

        var scenario = catalog.Get(run.ScenarioId);
        if (scenario?.Flow == null)
            return BadRequest(new { error = "This run has no conversation-flow document to update." });

        ScenarioFlowDocument updated;
        try
        {
            updated = ScenarioFlowGraphProjector.ApplyCanonicalLayouts(scenario.Flow, body.Layouts);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        var save = await catalog.SaveScenarioFlowAsync(run.ScenarioId, updated, ct);
        if (!save.Ok)
            return BadRequest(new { error = "Could not save layout.", details = save.Errors });

        var projection = ScenarioFlowGraphProjector.Project(updated)!;
        var layouts = projection.Layouts.ToDictionary(
            kv => kv.Key,
            kv => new ScenarioFlowNodeLayout { X = kv.Value.X, Y = kv.Value.Y },
            StringComparer.Ordinal);
        return Ok(new { layouts, scenarioId = run.ScenarioId });
    }
    [HttpPost("api/agent-runs/{id}/reply")]
    public Task<IActionResult> Reply(string id, ReplyRequest request, CancellationToken ct) => Guard(async () =>
        Ok(await runs.ReplyAsync(id, request.Revision, new(request.QuestionId, request.Choice, request.Text), ct)));
    [HttpPost("api/agent-runs/{id}/intervene")]
    public Task<IActionResult> Intervene(string id, [FromBody] InterveneRequest? request, CancellationToken ct) => Guard(async () =>
        Ok(await runs.RequestInterventionAsync(id, request?.Note, ct)));
    [HttpGet("api/agent-runs/{id}/bridge")]
    public Task<IActionResult> GetBridgeHistory(string id, CancellationToken ct) => Guard(async () =>
    {
        if (await runs.GetAsync(id, ct) == null) throw new KeyNotFoundException("Run not found.");
        var history = graphBridge != null ? await graphBridge.InspectHistoryAsync(id, ct) : Array.Empty<GraphBridgeEnvelope>();
        return Ok(history);
    });
    [HttpPost("api/agent-runs/{id}/bridge")]
    public Task<IActionResult> SendBridgeEnvelope(string id, BridgeSendRequest request, CancellationToken ct) => Guard(async () =>
    {
        if (graphBridge == null) throw new InvalidOperationException("Inter-graph bridge is not configured.");
        var from = await runs.GetAsync(id, ct) ?? throw new KeyNotFoundException("Sender run not found.");
        var to = await runs.GetAsync(request.ToRunId, ct) ?? throw new KeyNotFoundException("Target run not found.");
        var fromDir = from.Workflow == SceneStage3DScenario.WorkflowName ? SceneStage3DRoles.Director : SceneVideoRoles.Director;
        var toDir = to.Workflow == SceneStage3DScenario.WorkflowName ? SceneStage3DRoles.Director : SceneVideoRoles.Director;
        var env = await graphBridge.SendAsync(new GraphBridgeEnvelope(
            Guid.NewGuid().ToString("N"),
            from.Id,
            from.ScenarioId,
            fromDir,
            to.Id,
            to.ScenarioId,
            toDir,
            from.WorkspaceId,
            request.Kind,
            request.Intent,
            request.ShotId,
            request.StageId,
            request.StageRevision,
            request.CapturedPassAssetIds,
            request.Summary,
            DateTimeOffset.UtcNow), ct);
        return Ok(env);
    });
    [HttpPost("api/agent-runs/{id}/cancel")]
    public Task<IActionResult> Cancel(string id, CancellationToken ct) => Guard(async () => Ok(await runs.CancelAsync(id, ct)));
    private async Task<IActionResult> Guard(Func<Task<IActionResult>> action)
    {
        try { return await action(); }
        catch (SceneRenderInterventionException ex) { return StatusCode(503, new { error = ex.Message }); }
        catch (HttpRequestException) { return StatusCode(503, new { error = "Could not reach Cynelo. Check the connection and try again." }); }
        catch (KeyNotFoundException ex) { return NotFound(new { error = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return Conflict(new { error = ex.Message }); }
    }
}
