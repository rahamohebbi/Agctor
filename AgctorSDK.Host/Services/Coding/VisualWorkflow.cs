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
        if (status == "conflict") return "Draft preserved. Resolve the file conflict or regenerate the draft.";
        return (state.Applied ? "Changes merged." : "Draft ready.") + " Visual check " + status + ".";
    }

    internal async Task<string> CheckVisual()
    {
        try
        {
            if (Run.Reply == null)
            {
                state.Visual = null;
                var refreshed = state.Applied ? [] : CodingReviewer.Refresh(SourceRoot, state, ct);
                var scoped = VisualChecks.Scope(state);
                // Apply the existing grants for unmerged drafts and saved files respectively.
                var grant = state.Applied ? "Tester" : "Reviewer";
                var plan = sandbox.Prepare(grant, scoped.Input.Project, "visual", scoped, ct);
                if (plan?.Browser == null) return FinishVisual("unavailable", "No browser launch profile is available.");
                var supported = await model.SupportsVisionAsync(state, ct);
                var send = supported == true;
                var target = state.Applied ? "saved files" : "unmerged draft";
                var scope = plan.Browser.App == "diagram" ? "Check the Mermaid renderer (chat-diagrams.js) with sample data, without launching the full dashboard. " : "";
                var prepare = plan.PrepareBrowser ? "Microsandbox will download the browser image from Microsoft if it isn't cached. " : "";
                var pageCount = plan.Browser.Routes.Length + (plan.Browser.Responsive ? 1 : 0);
                var count = pageCount == 1 ? "one screenshot" : $"up to {pageCount} page screenshots";
                var comparison = plan.Browser.Compare ? "Run the previous version separately for a local comparison. " : "";
                var share = send
                    ? $"Send {count} to {state.Input.Model} at {state.Server?.Url} for review?"
                    : $"Vision support for {state.Input.Model} is {(supported == false ? "unavailable" : "unconfirmed")}. Only a screenshot gallery will be saved locally.";
                state.Visual = new("ready", plan.Command, !state.Applied, plan, send) { RefreshedFiles = refreshed };
                Run.Status = "waiting";
                Run.Question = new(Guid.NewGuid().ToString("N"), "visual",
                    $"{scope}{prepare}Run {plan.Project} ({target}, {plan.FileCount} files) in {plan.Provider} with {plan.Image} offline. {plan.Command}. {comparison}{share}",
                    send ? [new("capture", "Run & verify"), new("local", "Capture only"), new("skip", "Skip")] : [new("capture", "Capture only"), new("skip", "Skip")], false);
                return state.Applied ? "Changes merged. Visual check ready." : "Visual check ready for the draft.";
            }
            if (Run.Reply.Choice is not ("capture" or "local")) return FinishVisual("skipped", "No screenshot was taken.");
            if (state.Visual is not { Status: "ready" } ready) return FinishVisual("unavailable", "Request a fresh visual check.");
            state.Visual = ready with { SendToVision = ready.SendToVision && Run.Reply.Choice == "capture" };
            Run.Question = null;
            Run.Reply = null;
            Run.Phase = "BrowserCapture";
            return "Approved the visual check.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (DraftConflictException e) { return FinishVisual("conflict", e.Message); }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or InvalidDataException)
        {
            return FinishVisual("unavailable", e.Message.TakeText(300));
        }
        catch (Exception) { return FinishVisual("unavailable", "Could not prepare the visual check."); }
    }

    internal async Task<string> CaptureVisual()
    {
        try
        {
            var scoped = VisualChecks.Scope(state);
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
                var frames = workspace.Screenshots.Save(lease, result, targetPage);
                state.Visual = check with { Status = "captured", Screenshot = frames[0].Capture, Frames = frames };
                captured = true;
            }
            finally
            {
                if (!ct.IsCancellationRequested)
                    await workspace.Store.ActivityAsync(lease, "Sandbox", captured ? "Screenshot captured." : "Capture failed.", ct,
                        new("Sandbox", Member.Name, "BrowserCapture", exchange, FromKind: "tool", FromDetail: approval.Provider,
                            Operation: "Screenshot", Outcome: captured ? "completed" : "failed"));
            }
            Run.Phase = "VisualInspect";
            return state.Visual.Frames.Length == 1 ? "Captured one view for inspection." : $"Captured {state.Visual.Frames.Length} views for inspection.";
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

    internal Task<string> InspectVisual()
    {
        try
        {
            var check = state.Visual = VisualInspector.Inspect(workspace.Screenshots, Run.Id, state.Visual!, state);
            if (!check.SendToVision) return Task.FromResult(FinalVerdict(check));
            Run.Phase = "VisualReview";
            return Task.FromResult($"Marked {check.Frames.Sum(f => f.Marks?.Length ?? 0)} visual differences. Ready for Vision.");
        }
        catch (Exception)
        {
            return Task.FromResult(FinishVisual("inconclusive", "The screenshots could not be compared. Inspect the captures or recheck."));
        }
    }

    private string FinalVerdict(VisualCheck check)
    {
        var pages = check.Frames.Where(f => f.Step is "page" or "alternate").ToArray();
        string Label(VisualTest test) => pages.FirstOrDefault(f => f.Step == test.View) is { } f
            ? $"{test.Name} ({f.Width} × {f.Height})" : test.Name;
        var failed = check.Tests.FirstOrDefault(t => t.Status == "failed");
        var mismatch = pages.FirstOrDefault(f => f.Status == "failed");
        if (failed != null || mismatch != null)
            return FinishVisual("failed", failed != null ? Label(failed) + " failed." : mismatch!.Detail!);
        if (check.Tests.FirstOrDefault(t => t.Status != "passed") is { } missing)
            return FinishVisual("inconclusive", Label(missing) + " needs review.");
        if (!check.SendToVision) return FinishVisual("inconclusive", "Saved locally. No screenshot was sent to Vision.");
        if (pages.FirstOrDefault(f => f.Status != "passed") is { } uncertain)
            return FinishVisual("inconclusive", uncertain.Detail ?? "Some views could not be verified.");
        if (pages.FirstOrDefault(f => f.BrowserVerified) is { } fallback)
            return FinishVisual("passed", fallback.Detail!);
        return FinishVisual("passed", pages.Length == 1 ? pages[0].Detail! : $"Vision reviewed {pages.Length} views. Open the gallery for findings.");
    }

    internal async Task<string> See()
    {
        if (Run.Phase == "Vision") return await InspectImages();
        if (state.Visual is not { Status: "captured", SendToVision: true, Screenshot: { } key } check)
            return FinishVisual("inconclusive", "Request a fresh visual check.");
        // One page per turn. Never send interaction shots or baselines to Vision.
        var next = check.NextView;
        if (next == null && check.Frames.Length > 0) return FinalVerdict(check);
        VisualFinding finding;
        var browserVerified = false;
        string? unavailable = null;
        try
        {
            if (workspace.Screenshots.Read(Run.Id, next?.Capture ?? key) is not { } jpeg)
                finding = new("inconclusive", "Screenshot unavailable. Recheck this view.");
            else if (await model.SupportsVisionAsync(state, ct) != true)
                finding = new("inconclusive", unavailable = "The approved vision model is unavailable.");
            else
                finding = await AskModel(() => model.VerifyVisualAsync(state, jpeg, ct));
            if (finding.Verdict is not ("passed" or "failed" or "inconclusive") || string.IsNullOrWhiteSpace(finding.Evidence))
                finding = new("inconclusive", unavailable = "Vision returned no usable evidence.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            unavailable = ex switch
            {
                OperationCanceledException or TimeoutException => "Vision timed out.",
                System.Text.Json.JsonException => "Vision returned an invalid response.",
                _ => "Vision request failed."
            };
            finding = new("inconclusive", unavailable + " Inspect this view or retry.");
        }
        if (unavailable != null)
        {
            // Only substitute direct interaction evidence for an unavailable secondary
            // review. Never override a model finding or infer success from desktop alone.
            if (next?.Step == "alternate" && check.Approval?.Browser?.Fullscreen == true &&
                check.Frames.Any(f => f.Route == next.Route && f.Step == "page" && f.Status == "passed") &&
                check.Tests.Count(t => t.View == "alternate") == 3 && check.Tests.All(t => t.Status == "passed") &&
                !System.Text.RegularExpressions.Regex.IsMatch(state.Input.Goal, @"(?i)(mobile|phone|desktop|responsive|layout|breakpoints?|color|spacing|style|alignment)"))
            {
                browserVerified = true;
                finding = new("passed", $"Browser verified the fullscreen button, expansion and Escape at {next.Width} × {next.Height}. {unavailable} The primary view passed Vision.");
            }
        }
        if (next == null) return FinishVisual(finding.Verdict, finding.Evidence.Trim());
        var frames = check.Frames.Select(f => f == next
            ? f with { Status = finding.Verdict, Detail = finding.Evidence.Trim().TakeText(600), BrowserVerified = browserVerified } : f).ToArray();
        state.Visual = check with { Frames = frames };
        if (state.Visual.NextView != null)
            return $"Reviewed {next.Route} at {next.Width} × {next.Height} · {finding.Verdict}.";
        return FinalVerdict(state.Visual);
    }
}
