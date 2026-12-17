using AgctorSDK.Host.Services.Sandboxes;

namespace AgctorSDK.Host.Services.Coding;

internal sealed partial class CodingWork
{
    // Completing a check must never remove Merge, Ignore or Revert from the edit.
    private string FinishVisual(string status, string detail)
    {
        Run.Question = null;
        Run.Reply = null;
        Run.Status = "completed";
        var check = state.Visual ?? new VisualCheck(status, detail, !state.Applied);
        state.Visual = check with { Status = status, Detail = detail.TakeText(1200) };
        return (state.Applied ? "Changes merged." : "Draft ready.") + " Visual check " + status + ".";
    }

    internal async Task<string> CheckVisual()
    {
        try
        {
            if (Run.Reply == null) state.Visual = null;
            var scoped = VisualChecks.Scope(state);
            if (Run.Reply == null)
            {
                // Apply the existing grants for unmerged drafts and saved files respectively.
                var grant = state.Applied ? "Tester" : "Reviewer";
                var plan = sandbox.Prepare(grant, scoped.Input.Project, "visual", scoped, ct);
                if (plan?.Browser == null) return FinishVisual("unavailable", "No browser launch profile is available.");
                var supported = await model.SupportsVisionAsync(state, ct);
                var send = supported == true;
                var target = state.Applied ? "saved files" : "unmerged draft";
                var scope = plan.Browser.App == "diagram" ? "Check the Mermaid component with sample data, without launching the full dashboard. " : "";
                var prepare = plan.PrepareBrowser ? "Microsandbox will download the browser image from Microsoft if it isn't cached. " : "";
                var share = send
                    ? $"Send one screenshot to {state.Input.Model} at {state.Server?.Url} for review?"
                    : $"Vision support for {state.Input.Model} is {(supported == false ? "unavailable" : "unconfirmed")}. Only a screenshot will be saved locally.";
                state.Visual = new("ready", plan.Command, !state.Applied, plan, send);
                Run.Status = "waiting";
                Run.Question = new(Guid.NewGuid().ToString("N"), "visual",
                    $"{scope}{prepare}Run {plan.Project} ({target}, {plan.FileCount} files) in {plan.Provider} with {plan.Image} offline. {share}",
                    [new("capture", send ? "Run & verify" : "Capture only"), new("skip", "Skip")], false);
                return state.Applied ? "Changes merged. Visual check ready." : "Visual check ready for the draft.";
            }
            if (Run.Reply.Choice != "capture") return FinishVisual("skipped", "No screenshot was taken.");
            if (state.Visual is not { Status: "ready", Approval: { Browser: { } targetPage } approval } check ||
                approval.Suite != "visual" || approval.Project != scoped.Input.Project || check.Draft == state.Applied)
                return FinishVisual("unavailable", "Request a fresh visual check.");
            Run.Question = null;
            Run.Reply = null;
            var exchange = Guid.NewGuid().ToString("N");
            var activity = approval.PrepareBrowser ? $"Preparing Chromium for {targetPage.Route} in Microsandbox."
                : $"Opening {targetPage.Route} inside the sandbox.";
            await workspace.Store.ActivityAsync(lease, Member.Name, activity, ct,
                new(Member.Name, "Sandbox", Run.Phase, exchange, ToKind: "tool", ToDetail: approval.Provider,
                    Operation: "Screenshot", Outcome: "started"));
            var captured = false;
            try
            {
                var result = await sandbox.ExecuteAsync(approval, scoped, ct);
                if (result.Code != 0) return FinishVisual("unavailable", VisualBrowser.Failure(result.Code));
                var jpeg = VisualBrowser.Sanitize(result.Screenshot, targetPage);
                var key = workspace.Screenshots.Save(lease, jpeg);
                state.Visual = check with { Status = "captured", Screenshot = key };
                captured = true;
            }
            finally
            {
                if (!ct.IsCancellationRequested)
                    await workspace.Store.ActivityAsync(lease, "Sandbox", captured ? "Screenshot captured." : "Capture failed.", ct,
                        new("Sandbox", Member.Name, "VisualCheck", exchange, FromKind: "tool", FromDetail: approval.Provider,
                            Operation: "Screenshot", Outcome: captured ? "completed" : "failed"));
            }
            if (!check.SendToVision)
                return FinishVisual("inconclusive", "Screenshot saved locally. This model has no verified vision support.");
            Run.Phase = "VisualReview";
            return "Screenshot captured. Ready for Vision.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or InvalidDataException)
        {
            return FinishVisual("unavailable", e.Message.TakeText(300));
        }
        catch (Exception)
        {
            return FinishVisual("unavailable", "Could not prepare a valid screenshot. Check the sandbox runtime and image.");
        }
    }

    internal async Task<string> See()
    {
        if (Run.Phase == "Vision") return await InspectImages();
        try
        {
            if (state.Visual is not { Status: "captured", SendToVision: true, Screenshot: { } key } ||
                workspace.Screenshots.Read(Run.Id, key) is not { } jpeg ||
                await model.SupportsVisionAsync(state, ct) != true)
                return FinishVisual("inconclusive", "Screenshot or approved vision model unavailable. No image sent.");
            var finding = await AskModel(() => model.VerifyVisualAsync(state, jpeg, ct));
            if (finding.Verdict is not ("passed" or "failed" or "inconclusive") || string.IsNullOrWhiteSpace(finding.Evidence))
                return FinishVisual("inconclusive", "Vision returned no usable evidence.");
            return FinishVisual(finding.Verdict, finding.Evidence.Trim());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return FinishVisual("inconclusive", "Vision could not verify the result. Inspect the screenshot or retry.");
        }
    }
}
