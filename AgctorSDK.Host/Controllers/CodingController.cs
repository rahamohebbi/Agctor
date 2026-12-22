using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Coding;
using Microsoft.AspNetCore.Mvc;
using AgctorSDK.Host.Services.Models;
using System.Security.Cryptography;

namespace AgctorSDK.Host.Controllers;

[ApiController, LocalDashboard, Route("api/coding"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class CodingController(CodingWorkspace workspace, OllamaServers servers, IHttpClientFactory clients, CodingMemory memory, IWebHostEnvironment environment) : ControllerBase
{
    public sealed record Decision(long Revision, string QuestionId, string Choice, string? Text);

    public sealed record ProposalDecision(long Revision, string Choice);
    public sealed record RetryRequest(long Revision, string? Goal = null);

    [HttpGet]
    public IActionResult Home(CancellationToken ct)
    {
        var visible = workspace.Store.ListCodingTurns(ct)
            .Select(r => (Run: r, Input: JsonSerializer.Deserialize<CodingRequest>(r.InputJson, JsonSerializerOptions.Web)!))
            .Where(x => InWorkspace(x.Run.WorkspaceId, x.Input.Project)).ToArray();
        var selections = workspace.Selections.Read(visible.Select(x => x.Run.ThreadId));
        var projects = workspace.Projects().ToArray();
        var hostRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(environment.ContentRootPath));
        var agctorProjects = projects.Where(name => AgctorCheckout.Matches(workspace.Project(name))).ToArray();
        var runningProject = agctorProjects.FirstOrDefault(name =>
            Path.Combine(workspace.Project(name), "AgctorSDK.Host").Equals(hostRoot,
                OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
            System.IO.File.Exists(Path.Combine(hostRoot, "AgctorSDK.Host.csproj")));
        return Ok(new
        {
            workspace.Root, projects, agctorProjects, runningProject,
            selfProject = runningProject ?? (agctorProjects.Length == 1 ? agctorProjects[0] : null),
            model = servers.Read().EffectiveCoding.Model, chatProjects = true,
            team = CodingTeam.Members.Select(m => new { m.Name, m.Purpose, m.Phases }),
            stages = CodingFlow.Stages, contextWindow = CodingModel.ContextWindow, historyLimit = CodingMemory.Limit,
            historyLookback = CodingMemory.Lookback, historyBudget = CodingMemory.TokenBudget,
            runs = visible.Select(x =>
            {
                var threadId = x.Run.ThreadId;
                var selection = selections.GetValueOrDefault(threadId) ?? ChatProjects.From(x.Input);
                if (selection.Create && projects.Contains(selection.Projects[0])) selection = selection with { Create = false };
                return new { x.Run.Id, x.Run.Status, x.Run.CreatedAt, x.Input, threadId, selection };
            })
        });
    }

    private bool InWorkspace(string key, string project) => SourceFiles.Allowed(project) &&
        key == CodingFlow.Key(Path.Combine(workspace.Root, project));

    private bool InWorkspace(AgentRun run) => run.Workflow == "coding" &&
        run.State.TryGetProperty("input", out var input) && input.TryGetProperty("project", out var project) &&
        project.GetString() is { } name && InWorkspace(run.WorkspaceId, name);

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
    public Task<IActionResult> Start(CodingRequest input, [FromServices] IHostApplicationLifetime host, [FromQuery] bool gitOnly = false) =>
        // Once the complete body has arrived, navigation must not interrupt validation or enqueueing.
        Queue(input, host.ApplicationStopping, gitOnly: gitOnly);

    [HttpPost("runs/{id}/retry")]
    public async Task<IActionResult> Retry(string id, RetryRequest request, [FromServices] IHostApplicationLifetime host)
    {
        var ct = host.ApplicationStopping;
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null || run.Workflow != "coding") return NotFound();
        if (!run.IsTerminal || run.Revision != request.Revision)
            return Conflict(new { error = "This message has changed. Reopen the chat before retrying." });
        var old = CodingState.Read(run);
        if (old.Applied || old.Disposition == "merged")
            return Conflict(new { error = "Revert the merged changes first, or send a follow-up." });
        var input = old.Input;
        var path = workspace.Project(input.Project);
        if (run.WorkspaceId != CodingFlow.Key(path))
            return Conflict(new { error = "Project root changed. Refresh the conversation." });
        var thread = old.ThreadId ?? id;
        var selection = workspace.Selections.Read([thread]).GetValueOrDefault(thread);
        if (selection != null && !selection.Includes(input.ProjectNames))
            return Conflict(new { error = "Reattach the original projects before retrying this message." });
        if (selection != null && input.Mode == "git" && selection.Projects.FirstOrDefault() != input.Project)
            return Conflict(new { error = "The primary project has changed. Start a new Git request." });
        // Only the text is editable. Never silently send existing images to a different server.
        return await Queue(input with
        {
            Goal = request.Goal?.Trim() ?? input.Goal, Create = input.Create && !Directory.Exists(path),
            ServerId = input.ServerId ?? old.Server?.Id
        }, ct, run, old.PhotoCount);
    }

    private async Task<IActionResult> Queue(CodingRequest input, CancellationToken ct, AgentRun? retry = null, int photoCount = 0,
        bool gitOnly = false)
    {
        var path = workspace.Project(input.Project);
        if (!Guid.TryParse(input.RequestId, out _) || string.IsNullOrWhiteSpace(input.Goal) || input.Goal.Length > 4000)
            return BadRequest(new { error = "Provide a project, model, request ID and task up to 4,000 characters." });
        if (input.ProjectNames.FirstOrDefault() != input.Project || input.Multi && input.Mode == null)
            return BadRequest(new { error = "Choose a primary project and a chat mode." });
        workspace.ValidateProjects(ChatProjects.From(input));
        var command = input.Mode is "auto" or "ask" && input.Images is not { Length: > 0 } && photoCount == 0
            ? RepositoryRequest.Parse(input.Goal, false, input.Project) : null;
        var git = input.Mode == "git" || command != null && (input.Mode == "auto" || command.Action == "status");
        var suite = input.Mode switch
        {
            "draft" => "test",
            "coding-tests" or "draft-coding" => "coding",
            "test" or "unit" or "integration" => input.Mode,
            "auto" when photoCount == 0 && input.Images is not { Length: > 0 } =>
                input.Goal.Trim().TrimEnd('.', '!').ToLowerInvariant() switch
                {
                    "run unit tests" or "run the unit tests" => "unit",
                    "run integration tests" or "run the integration tests" => "integration",
                    "run tests" or "run all tests" or "run the tests" => "test",
                    "run coding tests" or "run the coding tests" or "run agctor coding tests" when AgctorCheckout.Matches(path) => "coding",
                    _ => null
                },
            _ => null
        };
        var draft = input.Mode is "draft" or "draft-coding";
        if (suite == "coding" && !AgctorCheckout.Matches(path))
            return BadRequest(new { error = "Choose an AGCTOR checkout as the primary project for coding tests." });
        if (gitOnly && !git && suite == null)
            return BadRequest(new { modelRequired = true, error = "Select a model for this request." });
        OllamaServer? server = null;
        if (git || suite != null)
        {
            if (input.Create && !draft) return BadRequest(new { error = "Create the project first, then use Git or run checks." });
            input = input with { Mode = git ? "git" : input.Mode, Model = null, ServerId = null };
        }
        else
        {
            var settings = servers.Read();
            server = settings.Find(input.ServerId ?? settings.EffectiveCoding.ServerId);
            if (input.Model == null && server.Id != settings.EffectiveCoding.ServerId)
                return BadRequest(new { error = "Select a model on the chosen server." });
            input = input with { ServerId = server.Id, Model = input.Model ?? settings.EffectiveCoding.Model };
            OllamaServers.ValidateChoice(new(server.Id, input.Model));
        }
        if (input.Mode is not (null or "git" or "auto" or "ask" or "edit" or "review" or "draft" or "test" or "unit" or "integration" or "coding-tests" or "draft-coding"))
            return BadRequest(new { error = "Unknown coding mode." });
        if (draft && (input.ParentId == null || input.Multi))
            return BadRequest(new { error = "Test a draft immediately after a single-project proposal." });
        var photos = input.Images ?? [];
        input = input with { Images = null };
        if (retry == null) photoCount = photos.Length;
        if (photoCount > 0)
        {
            if (input.Mode is not ("auto" or "ask" or "edit" or "review"))
                return BadRequest(new { error = "Use Auto, Ask only, Edit or Review for a photo message." });
            if (retry == null) CodingPhotos.Validate(photos);
            var supported = await ModelCapabilitiesService.CheckVisionAsync(clients, server!, input.Model!, ct);
            if (PhotoWarning(supported, input.Model!) is { } warning)
                return BadRequest(new { error = warning });
        }
        var id = retry?.Id ?? Guid.NewGuid().ToString("N");
        var state = new CodingState(input) { Server = server, ThreadId = id, PhotoCount = photoCount };
        if (input.ParentId != null)
        {
            var history = new List<(string Id, CodingTurn Turn)>();
            await foreach (var previous in Walk(input.ParentId, null, CodingMemory.Lookback, ct))
            {
                var last = CodingState.Read(previous);
                if (!previous.IsTerminal) return Conflict(new { error = "Finish or stop the current message first." });
                if (previous.Id == input.ParentId)
                {
                    state.ThreadId = last.ThreadId ?? previous.Id;
                    var current = workspace.Selections.Read([state.ThreadId]).GetValueOrDefault(state.ThreadId) ?? ChatProjects.From(last.Input);
                    if (retry == null && !current.Projects.SequenceEqual(input.ProjectNames))
                        return Conflict(new { error = "This chat's projects have changed. Reopen it before sending." });
                }
                // Keep old turns visible, but do not feed removed projects' snippets or test logs to the model.
                if (!ChatProjects.From(input).Includes(last.Input.ProjectNames)) continue;
                history.Add((previous.Id, HistoryTurn(previous, last, history.Count == 0)));
            }
            if (!git && suite == null) await memory.RecallAsync(state, history, ct);
        }
        state.Suite = suite;
        var phase = git ? "Git" : photoCount > 0 ? "Vision" : draft ? "CheckDraft" : suite == null ? "RouteRag" : "Verify";
        var snapshot = JsonSerializer.SerializeToElement(state, JsonSerializerOptions.Web);
        if (retry != null)
        {
            var restarted = workspace.Store.Restart(id, retry.Revision, phase, snapshot, ct);
            workspace.Wake();
            return Ok(new { id, run = Message(restarted) });
        }
        var requestHash = SourceFiles.Hash(JsonSerializer.Serialize(input) +
            string.Concat(photos.Select(photo => Convert.ToHexString(SHA256.HashData(photo)))));
        var run = await workspace.Store.CreateWithAttachmentsAsync(new AgentRun
        {
            Id = id,
            RequestId = input.RequestId, RequestHash = requestHash,
            WorkspaceId = CodingFlow.Key(path), Workflow = "coding", ScenarioId = "coding", Phase = phase,
            Summary = "Queued for the coding agent.", State = snapshot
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

    private static CodingTurn HistoryTurn(AgentRun previous, CodingState last, bool latest)
    {
        // Repository output and arbitrary commit text must not enter an LLM prompt.
        if (last.Input.Mode == "git") return new("Git request", "Git " + previous.Status + ".");
        var answer = last.Answer ?? previous.Summary;
        if (last.Visual is { } check && last.Disposition is "proposed" or "merged")
        {
            var failures = check.Tests.Where(t => t.Status != "passed").Select(t => t.Name).Take(4);
            answer = $"Visual QA {check.Status} ({last.Disposition}). {check.Detail.TakeText(500)} " +
                $"{check.Approval?.PreviewWarning} {string.Join(", ", failures)}\n" + answer;
        }
        if (last.Changes.Count > 0)
        {
            answer += " " + (last.Disposition ?? previous.Status) + ": " + string.Join(", ",
                last.Changes.Select(c => (c.Delete ? "delete " : c.Hash == null ? "create " : "edit ") + c.Path));
            if (latest && last.Disposition == "proposed")
            {
                if (last.Review?.HostErrors is { Length: > 0 } errors)
                    answer = "Host C# diagnostics for the unmerged proposal: " + string.Join("\n", errors).TakeText(900) + "\n" + answer;
                answer += " Draft only: " + JsonSerializer.Serialize(last.Changes.Where(c => !c.Delete).Select(c => c.Edits)).TakeText(2400);
            }
        }
        if (last.Output != null && last.Sandbox == null) answer += " " + last.Output.TakeText(1600);
        return new(last.Input.Goal.TakeText(600), answer.TakeText(latest ? 3200 : 900));
    }

    // The most recent eligible turn has a larger allowance. Expose lengths only so the
    // browser can update the estimate when a user attaches or removes a project.
    private static int TurnTokens(AgentRun run, CodingState state, bool latest) =>
        CodingMemory.Tokens(HistoryTurn(run, state, latest));

    // Keep the source excerpts, undo data and historical model context out of routine chat polling.
    private static object Message(AgentRun run)
    {
        var s = CodingState.Read(run);
        return new
        {
            run.Id, run.Status, run.Summary, run.Revision, run.Phase, run.IsTerminal, run.Question, run.ActiveCalls, run.Reply,
            state = new
            {
                s.Usage, s.Review, s.Sandbox, s.Visual,
                recall = s.Recall == null ? null : new { s.Recall.Provider, s.Recall.Eligible,
                    count = s.Recall.Turns.Length, tokens = s.Recall.Turns.Sum(t => t.Tokens),
                    relevant = s.Recall.Turns.Count(t => t.Reason == "relevant") },
                historyTokens = run.IsTerminal ? new { latest = TurnTokens(run, s, true), older = TurnTokens(run, s, false) } : null,
                s.Input, s.PhotoCount, s.Vision, s.Answer, s.Disposition, s.Output, s.Test, s.Server, s.Plan, s.Applied, s.Attempts,
                changes = s.Changes.Select(c => new { c.Path, c.Check, c.Hash, c.Edits, c.Delete }),
                s.Route, s.Retrieval,
                sources = s.Context?.Hits.Select(h => new { h.Path, h.Line }),
                limited = s.Context?.Limited
            }
        };
    }

    [HttpGet("runs/{id}/conversation")]
    public async Task<IActionResult> Conversation(string id, [FromQuery] string project, CancellationToken ct)
    {
        var messages = new List<object>();
        await foreach (var run in Walk(id, project, CodingMemory.Lookback, ct))
            messages.Add(Message(run));
        messages.Reverse();
        return Ok(messages);
    }

    public sealed record ProjectIndexRequest(string Project, bool IncludeGraph = false);

    [HttpPost("source-index")]
    public async Task<IActionResult> SourceIndexForProject(ProjectIndexRequest request,
        [FromServices] SourceIndex index, CancellationToken ct)
    {
        try
        {
            var root = workspace.Project(request.Project);
            if (!Directory.Exists(root)) return NotFound(new { error = "Project folder is unavailable." });
            var map = await index.MapAsync(root, ct);
            if (request.IncludeGraph) return Ok(map);
            return Ok(new { files = map.Paths.Length, map.Reused, map.Limited, map.Persisted });
        }
        catch (ArgumentException) { return BadRequest(new { error = "Select an existing project folder." }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Conflict(new { error = "Could not refresh this index. Check folder access and retry." }); }
    }

    [HttpGet("runs/{id}/memory")]
    public async Task<IActionResult> Memory(string id, CancellationToken ct)
    {
        var graph = new CodingMemoryGraph();
        ChatProjects? selected = null;
        await foreach (var run in Walk(id, null, CodingMemory.Lookback, ct))
        {
            var state = CodingState.Read(run);
            var thread = state.ThreadId ?? run.Id;
            selected ??= workspace.Selections.Read([thread]).GetValueOrDefault(thread) ?? ChatProjects.From(state.Input);
            if (selected.Includes(state.Input.ProjectNames)) graph.Include(run, state);
        }
        return Ok(graph.Build(id));
    }

    [HttpGet("runs/{id}/screenshot/{capture}")]
    public async Task<IActionResult> Screenshot(string id, string capture, CancellationToken ct)
    {
        var run = await workspace.Store.GetAsync(id, ct);
        if (run?.Workflow != "coding") return NotFound();
        var state = CodingState.Read(run);
        if (state.Visual is not { } check ||
            check.Screenshot != capture && !check.Frames.Any(f => f.Capture == capture || f.Before == capture) ||
            run.WorkspaceId != CodingFlow.Key(workspace.Project(state.Input.Project)))
            return NotFound();
        var bytes = workspace.Screenshots.Read(id, capture);
        return bytes == null ? NotFound() : Ok(new { jpeg = bytes });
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

    [HttpGet("runs/{id}/files")]
    public async Task<IActionResult> FileProgress(string id, [FromQuery] long revision,
        [FromServices] CodingFileAgent editor, CancellationToken ct)
    {
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null || run.Workflow != "coding" ||
            run.WorkspaceId != CodingFlow.Key(workspace.Project(CodingState.Read(run).Input.Project)))
            return NotFound();
        if (run.Revision != revision || run.IsTerminal || editor.Preview(id, revision) is not { } preview)
            return NoContent();

        Response.ContentType = "application/x-ndjson";
        Response.Headers["X-Accel-Buffering"] = "no";
        var seen = -1;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(125));
        do
        {
            if (preview.Snapshot(ref seen) is { } frame)
            {
                await Response.WriteAsync(JsonSerializer.Serialize(frame) + "\n", ct);
                await Response.Body.FlushAsync(ct);
            }
            if (editor.Preview(id, revision) != preview) break;
        } while (await timer.WaitForNextTickAsync(ct));
        return new EmptyResult();
    }

    [HttpGet("runs/{id}/graph")]
    public async Task<IActionResult> Graph(string id, long after = 0, CancellationToken ct = default)
    {
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null || !InWorkspace(run)) return NotFound();
        var graph = await workspace.Store.GraphAsync(id, ct);
        var events = await workspace.Store.EventsAsync(id, after, ct);
        // Old conversations keep their original audit records and appear under the current coding role.
        if (graph.Nodes.Any(n => CodingTeam.DisplayName(n.Id) != n.Id))
        {
            static string Name(string id) => CodingTeam.DisplayName(id);
            graph = graph with
            {
                Nodes = graph.Nodes.Select(n => n with { Id = Name(n.Id) }).DistinctBy(n => n.Id).ToArray(),
                Edges = graph.Edges.Select(e => e with { From = Name(e.From), To = Name(e.To) }).ToArray(),
                ActiveCalls = graph.ActiveCalls?.Select(c => c with { From = Name(c.From), To = Name(c.To) }).ToArray()
            };
            events = events.Select(e => e with
            {
                Agent = Name(e.Agent),
                Route = e.Route is { } route ? route with { From = Name(route.From), To = Name(route.To) } : null
            }).ToArray();
        }
        return Ok(new { terminal = run.IsTerminal, graph, events });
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
            ("proposed" or "merged", "visual") => "VisualCheck",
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
        if (compact && revision is >= 0 && workspace.Store.PollCodingTurn(id, revision.Value, ct) is { } poll)
        {
            if (!InWorkspace(poll.WorkspaceId, poll.Project)) return NotFound();
            return Ok(new { revision, activeCalls = poll.Calls });
        }
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null || !InWorkspace(run)) return NotFound();
        if (compact) return Ok(new { run = Message(run) });
        var events = await workspace.Store.EventsAsync(id, 0, ct);
        return Ok(new { run, events });
    }

    [HttpPost("runs/{id}/reply")]
    public async Task<IActionResult> Reply(string id, Decision decision, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(decision.Choice) || decision.Choice == "revise" && string.IsNullOrWhiteSpace(decision.Text))
            return BadRequest(new { error = "Enter revision instructions." });
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null || !InWorkspace(run)) return NotFound();
        await workspace.Store.ReplyAsync(id, decision.Revision, new(decision.QuestionId, decision.Choice, decision.Text), ct);
        workspace.Wake();
        return Ok(new { id });
    }

    [HttpPost("runs/{id}/cancel")]
    public async Task<IActionResult> Cancel(string id, CancellationToken ct)
    {
        var run = await workspace.Store.GetAsync(id, ct);
        if (run == null || !InWorkspace(run)) return NotFound();
        await workspace.Store.CancelAsync(id, ct);
        return Ok(new { id });
    }
}
