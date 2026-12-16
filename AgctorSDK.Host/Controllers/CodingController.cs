using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Coding;
using Microsoft.AspNetCore.Mvc;
using AgctorSDK.Host.Services.Models;
using System.Security.Cryptography;

namespace AgctorSDK.Host.Controllers;

[ApiController, LocalDashboard, Route("api/coding"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CodingController(CodingWorkspace workspace, OllamaServers servers, IHttpClientFactory clients) : ControllerBase
{
    public sealed record Decision(long Revision, string QuestionId, string Choice, string? Text);

    public sealed record ProposalDecision(long Revision, string Choice);

    [HttpGet]
    public async Task<IActionResult> Home(CancellationToken ct)
    {
        var runs = await workspace.Store.ListAsync("coding", ct);
        var visible = runs.Select(r => (Run: r, State: CodingState.Read(r)))
            .Where(x => x.Run.WorkspaceId == CodingFlow.Key(Path.Combine(workspace.Root, x.State.Input.Project))).ToArray();
        var selections = workspace.Selections.Read(visible.Select(x => x.State.ThreadId ?? x.Run.Id));
        var projects = workspace.Projects().ToArray();
        return Ok(new
        {
            workspace.Root, projects, model = servers.Read().EffectiveCoding.Model, chatProjects = true,
            stages = CodingFlow.Stages,
            runs = visible.Select(x =>
            {
                var threadId = x.State.ThreadId ?? x.Run.Id;
                var selection = selections.GetValueOrDefault(threadId) ?? ChatProjects.From(x.State.Input);
                if (selection.Create && projects.Contains(selection.Projects[0])) selection = selection with { Create = false };
                return new { x.Run.Id, x.Run.Status, x.Run.CreatedAt, x.State.Input, threadId, selection };
            })
        });
    }

    [HttpPost("runs/{id}/projects")]
    public async Task<IActionResult> SetProjects(string id, ChatProjects selection, CancellationToken ct)
    {
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null || run.Workflow != "coding") return NotFound();
        var state = CodingState.Read(run);
        if (run.WorkspaceId != CodingFlow.Key(Path.Combine(workspace.Root, state.Input.Project)))
            return Conflict(new { error = "Project root changed. Refresh the conversation." });
        if (!run.IsTerminal) return Conflict(new { error = "Finish or stop this message before changing projects." });
        workspace.ValidateProjects(selection);
        if (!workspace.Selections.TrySave(state.ThreadId ?? run.Id, selection))
            return Conflict(new { error = "Finish or stop the active message in this chat before changing projects." });
        return Ok(selection);
    }

    [HttpPost("vision")]
    public async Task<IActionResult> Vision(OllamaChoice choice, CancellationToken ct)
    {
        OllamaServers.ValidateChoice(choice);
        var server = servers.Read().Find(choice.ServerId);
        var supported = await ModelCapabilitiesService.CheckVisionAsync(clients, server, choice.Model, ct);
        return Ok(new { supported, warning = PhotoWarning(supported, choice.Model) });
    }

    private static string? PhotoWarning(bool? supported, string model) => supported switch
    {
        true => null,
        false => $"{model} cannot read photos. Choose a vision model or remove the photos.",
        null => $"Could not verify photo support for {model}. Check the server, choose a vision model or remove the photos."
    };

    [HttpPost("runs"), RequestSizeLimit(12 * 1024 * 1024)]
    public async Task<IActionResult> Start(CodingRequest input, CancellationToken ct)
    {
        var path = workspace.Project(input.Project);
        var settings = servers.Read();
        var server = settings.Find(input.ServerId ?? settings.EffectiveCoding.ServerId);
        if (input.Model == null && server.Id != settings.EffectiveCoding.ServerId)
            return BadRequest(new { error = "Select a model on the chosen server." });
        input = input with { ServerId = server.Id, Model = input.Model ?? settings.EffectiveCoding.Model };
        OllamaServers.ValidateChoice(new(server.Id, input.Model));
        if (!Guid.TryParse(input.RequestId, out _) || string.IsNullOrWhiteSpace(input.Goal) || input.Goal.Length > 4000)
            return BadRequest(new { error = "Provide a project, model, request ID and task up to 4,000 characters." });
        if (input.ProjectNames.FirstOrDefault() != input.Project || input.Multi && input.Mode == null)
            return BadRequest(new { error = "Choose a primary project and a chat mode." });
        workspace.ValidateProjects(ChatProjects.From(input));
        if (input.Mode is not (null or "auto" or "ask" or "edit" or "test" or "unit" or "integration"))
            return BadRequest(new { error = "Unknown coding mode." });
        var photos = input.Images ?? [];
        input = input with { Images = null };
        if (photos.Length > 0)
        {
            if (input.Mode is not ("auto" or "ask" or "edit"))
                return BadRequest(new { error = "Use Auto, Ask only or Edit for a photo message." });
            CodingPhotos.Validate(photos);
            var supported = await ModelCapabilitiesService.CheckVisionAsync(clients, server, input.Model, ct);
            if (PhotoWarning(supported, input.Model) is { } warning)
                return BadRequest(new { error = warning });
        }
        var id = Guid.NewGuid().ToString("N");
        var state = new CodingState(input) { Server = server, ThreadId = id, PhotoCount = photos.Length };
        if (input.ParentId != null)
        {
            var history = new List<CodingTurn>();
            await foreach (var previous in Walk(input.ParentId, null, 6, ct))
            {
                var last = CodingState.Read(previous);
                if (!previous.IsTerminal) return Conflict(new { error = "Finish or stop the current message first." });
                if (previous.Id == input.ParentId)
                {
                    state.ThreadId = last.ThreadId ?? previous.Id;
                    var current = workspace.Selections.Read([state.ThreadId]).GetValueOrDefault(state.ThreadId) ?? ChatProjects.From(last.Input);
                    if (!current.Projects.SequenceEqual(input.ProjectNames))
                        return Conflict(new { error = "This chat's projects have changed. Reopen it before sending." });
                }
                // Keep old turns visible, but do not feed removed projects' snippets or test logs to the model.
                if (!ChatProjects.From(input).Includes(last.Input.ProjectNames)) continue;
                var answer = last.Answer ?? previous.Summary;
                if (last.Changes.Count > 0)
                {
                    answer += " " + (last.Disposition ?? previous.Status) + ": " + string.Join(", ", last.Changes.Select(c => c.Path));
                    if (history.Count == 0 && last.Disposition == "proposed")
                        answer += " Draft only: " + JsonSerializer.Serialize(last.Changes.Select(c => c.Edits)).TakeText(2400);
                }
                if (last.Output != null) answer += " " + last.Output.TakeText(1600);
                history.Add(new(last.Input.Goal.TakeText(600), answer.TakeText(history.Count == 0 ? 3200 : 900)));
            }
            history.Reverse();
            state.History = history.ToArray();
        }
        state.Suite = input.Mode switch
        {
            "test" or "unit" or "integration" => input.Mode,
            "auto" when photos.Length == 0 => input.Goal.Trim().TrimEnd('.', '!').ToLowerInvariant() switch
            {
                "run unit tests" or "run the unit tests" => "unit",
                "run integration tests" or "run the integration tests" => "integration",
                "run tests" or "run all tests" or "run the tests" => "test",
                _ => null
            },
            _ => null
        };
        var requestHash = SourceFiles.Hash(JsonSerializer.Serialize(input) +
            string.Concat(photos.Select(photo => Convert.ToHexString(SHA256.HashData(photo)))));
        var run = await workspace.Store.CreateWithAttachmentsAsync(new AgentRun
        {
            Id = id,
            RequestId = input.RequestId, RequestHash = requestHash,
            WorkspaceId = CodingFlow.Key(path), Workflow = "coding", ScenarioId = "coding", Phase = state.Suite == null ? "Index" : "Verify",
            Summary = "Queued for the coding agent.", State = JsonSerializer.SerializeToElement(state, JsonSerializerOptions.Web)
        }, photos, ct);
        workspace.Wake();
        return Ok(new { run.Id });
    }

    private async IAsyncEnumerable<AgentRun> Walk(string id, string? project, int limit,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        string? thread = null;
        string? cursor = id;
        while (cursor != null && limit-- > 0)
        {
            var run = await workspace.Store.GetAsync(cursor, ct);
            if (run == null || run.Workflow != "coding")
                throw new ArgumentException("Coding conversation not found.");
            var state = CodingState.Read(run);
            var current = state.ThreadId ?? run.Id;
            if (run.WorkspaceId != CodingFlow.Key(Path.Combine(workspace.Root, state.Input.Project)) ||
                (thread != null && current != thread) || (cursor == id && project != null && state.Input.Project != project))
                throw new ArgumentException("The conversation does not belong to this project.");
            thread = current;
            yield return run;
            cursor = state.Input.ParentId;
        }
    }

    // Keep the source excerpts, undo data and historical model context out of routine chat polling.
    private static object Message(AgentRun run)
    {
        var s = CodingState.Read(run);
        return new
        {
            run.Id, run.Status, run.Summary, run.Revision, run.Phase, run.IsTerminal, run.Question, run.ActiveCalls, run.Reply,
            state = new
            {
                s.Input, s.PhotoCount, s.Answer, s.Disposition, s.Output, s.Test, s.Server, s.Plan, s.Applied, s.Attempts,
                changes = s.Changes.Select(c => new { c.Path, c.Check, c.Hash, c.Edits }),
                sources = s.Context?.Hits.Select(h => new { h.Path, h.Line }),
                limited = s.Context?.Limited
            }
        };
    }

    [HttpGet("runs/{id}/conversation")]
    public async Task<IActionResult> Conversation(string id, [FromQuery] string project, CancellationToken ct)
    {
        var messages = new List<object>();
        await foreach (var run in Walk(id, project, 30, ct))
            messages.Add(Message(run));
        messages.Reverse();
        return Ok(messages);
    }

    [HttpGet("runs/{id}/photos")]
    public async Task<IActionResult> Photos(string id, CancellationToken ct)
    {
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null || run.Workflow != "coding" ||
            run.WorkspaceId != CodingFlow.Key(workspace.Project(CodingState.Read(run).Input.Project)))
            return NotFound();
        return Ok(workspace.Store.ReadAttachments(id, ct));
    }

    [HttpGet("runs/{id}/graph")]
    public async Task<IActionResult> Graph(string id, long after = 0, CancellationToken ct = default)
    {
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null) return NotFound();
        return Ok(new { terminal = run.IsTerminal, graph = await workspace.Store.GraphAsync(id, ct), events = await workspace.Store.EventsAsync(id, after, ct) });
    }

    [HttpPost("runs/{id}/changes")]
    public async Task<IActionResult> Changes(string id, ProposalDecision decision, CancellationToken ct)
    {
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null) return NotFound();
        var s = CodingState.Read(run);
        if (run.WorkspaceId != CodingFlow.Key(workspace.Project(s.Input.Project)))
            return Conflict(new { error = "Project root changed." });
        var phase = (s.Disposition, decision.Choice) switch
        {
            ("proposed", "merge") => "Apply",
            ("proposed", "ignore") => "Ignore",
            ("merged", "revert") => "Revert",
            _ => throw new InvalidOperationException("This action is unavailable for the selected changes.")
        };
        var thread = s.ThreadId ?? run.Id;
        var selection = workspace.Selections.Read([thread]).GetValueOrDefault(thread);
        if (phase != "Ignore" && selection != null && !selection.Includes(s.Changes.Select(c => s.Input.Target(c.Path)).ToArray()))
            return Conflict(new { error = "Reattach the affected projects to this chat before merging or reverting." });
        workspace.Store.ResumeCompleted(id, decision.Revision, phase, $"Requested {decision.Choice}.");
        workspace.Wake();
        return Ok(new { id });
    }

    [HttpGet("runs/{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken ct, [FromQuery] bool compact = false, [FromQuery] long? revision = null)
    {
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null) return NotFound();
        if (compact)
        {
            if (run.Revision == revision && !run.IsTerminal) return Ok(new { run.Revision, run.ActiveCalls });
            return Ok(new { run = Message(run) });
        }
        var events = await workspace.Store.EventsAsync(id, 0, ct);
        return Ok(new { run, events });
    }

    [HttpPost("runs/{id}/reply")]
    public async Task<IActionResult> Reply(string id, Decision decision, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(decision.Choice) || decision.Choice == "revise" && string.IsNullOrWhiteSpace(decision.Text))
            return BadRequest(new { error = "Enter revision instructions." });
        await workspace.Store.ReplyAsync(id, decision.Revision, new(decision.QuestionId, decision.Choice, decision.Text), ct);
        workspace.Wake();
        return Ok(new { id });
    }

    [HttpPost("runs/{id}/cancel")]
    public async Task<IActionResult> Cancel(string id, CancellationToken ct)
    {
        var run = await workspace.Store.GetAsync(id, ct);
        if (run?.Phase is "Apply" or "Revert") return Conflict(new { error = "A file operation cannot be stopped." });
        await workspace.Store.CancelAsync(id, ct);
        return Ok(new { id });
    }
}
