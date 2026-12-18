using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Workflows;

namespace AgctorSDK.Host.Services.Coding;

/// <summary>Checkpoint after every specialist turn, including each individual file and repair.</summary>
public sealed class CodingFlow(CodingWorkspace workspace, CodingRetrieval index, ICodingModel model, CodingFileAgent editor, IAgentSandbox sandbox)
{
    public static readonly string[] Stages = CodingTeam.Members.SelectMany(m => m.Phases).ToArray();

    public Task StepAsync(AgentRunLease lease, CancellationToken ct) =>
        StepAsync(lease, (member, work) => member.Execute(work), ct);

    internal async Task StepAsync(AgentRunLease lease, Func<CodingSpecialist, CodingWork, Task<string>> dispatch, CancellationToken ct)
    {
        var run = lease.Run;
        var role = run.Phase;
        var member = CodingTeam.ForPhase(role);
        var mailbox = member.Name;
        var state = CodingState.Read(run);
        var exchange = Guid.NewGuid().ToString("N");
        run.Status = "running";
        await workspace.Store.ActivityAsync(lease, run.Coordinator, $"Starting {mailbox}", ct,
            new(run.Coordinator, mailbox, role, exchange, Operation: role, Outcome: "started"));
        string summary;
        try
        {
            if (++run.Steps > 80) throw new InvalidOperationException("Step limit reached. Start a smaller task.");
            var root = workspace.Project(state.Input.Project);
            if (run.WorkspaceId != Key(root)) throw new InvalidOperationException("Coding root changed. Start a fresh run.");
            // A different tab may have detached a project between a request and its dispatch.
            if (role is not ("Ignore" or "Review"))
            {
                var thread = state.ThreadId ?? run.Id;
                var selection = workspace.Selections.Read([thread]).GetValueOrDefault(thread);
                var required = role is "Apply" or "Revert"
                    ? state.Changes.Select(change => state.Input.Target(change.Path)).ToArray()
                    : state.Input.ProjectNames;
                if (selection != null && (!selection.Includes(required) ||
                    role == "Git" && selection.Projects.FirstOrDefault() != state.Input.Project))
                    throw new InvalidOperationException("Projects changed. Reopen the chat before continuing.");
            }
            summary = await dispatch(member, new CodingWork(workspace, index, model, editor, sandbox, lease, state, root, ct));
            state.Error = null;
            state.Attempts = 0;
        }
        catch (Exception ex) when ((role is "Vision" or "Code" or "Plan" or "Discuss" or "Critique") &&
            ex is ArgumentException or JsonException or System.Xml.XmlException && state.Attempts < 2)
        {
            state.Attempts++;
            state.Error = ex.Message.TakeText(400);
            summary = $"Correcting {mailbox} output ({state.Attempts}/2). {state.Error}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            run.Status = "failed";
            summary = ex switch
            {
                HttpRequestException => $"Cannot reach the selected Ollama model. {ex.Message}",
                OperationCanceledException => "Model or test deadline exceeded.",
                _ => ex.Message.TakeText(600)
            };
        }
        run.DueAt = DateTimeOffset.UtcNow;
        run.State = JsonSerializer.SerializeToElement(state, JsonSerializerOptions.Web);
        var failed = run.Status == "failed" ||
            (role is "VisualCheck" or "VisualReview" or "BrowserCapture" or "VisualInspect" && state.Visual?.Status is "failed" or "unavailable" or "conflict");
        await workspace.Store.SaveAsync(lease, mailbox, run.Status, summary, ct,
            new(mailbox, run.Coordinator, role, exchange, Operation: role, Outcome: failed ? "failed" : "completed"));
    }

    public static string Key(string path) => SourceFiles.Hash(path.Normalize().ToUpperInvariant());
}
