using AgctorSDK.Core.Workflows;

namespace AgctorSDK.Host.Services.VideoWorkflow;

public sealed partial class SceneVideoLoop
{
    private async Task<string> RequestDirectorAdviceAsync(AgentRun run, SceneVideoState state,
        SceneVideoClip clip, CancellationToken ct)
    {
        var choices = SceneDirectorRecovery.Options(state, clip);
        string? choice = null;
        if (choices.Count > 0 && directorAdvisor != null)
        {
            try
            {
                var advice = await directorAdvisor.RecommendAsync(state, choices, ct);
                if (advice != null && choices.Contains(advice, StringComparer.Ordinal)) choice = advice;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Director advice unavailable for run {RunId}", run.Id);
            }
        }
        ct.ThrowIfCancellationRequested();
        state.DirectorProposal = new(RenderKey(run, state), clip.ProviderJobId, state.WorkspaceRevision, choice);
        run.Phase = "director-review";
        return choice == null ? "No valid recommendation. The Director will apply the fallback rules."
            : "The Planner returned a recommendation for this take.";
    }

    private async Task<string> DecideTakeAsync(AgentRun run, SceneVideoState state,
        SceneVideoClip clip, string label, CancellationToken ct)
    {
        var proposal = state.DirectorProposal;
        var options = SceneDirectorRecovery.Options(state, clip);
        var protectEnding = options.Contains("protect-ending");
        if (!protectEnding && options.Count > 0 && proposal == null && directorAdvisor != null)
        {
            run.Phase = "director-advice";
            return "Asking the Planner to compare the current crew findings with the intended shot.";
        }
        // Revalidate on the Director's own tick, including after an actor restart. The
        // renderer checks Scene Memory again immediately before any external write.
        if (await UnchangedAsync(run, state, ct) == null)
        {
            state.DirectorProposal = null;
            SceneDirectorRecovery.Record(state, run.Phase, "Pause the decision",
                "Scene Memory changed since the crew review.", "The previous take is preserved.", index: state.Current);
            return "The shot changed during review.";
        }
        state.DirectorProposal = null;
        var current = proposal == null || proposal.RenderKey == RenderKey(run, state) &&
            proposal.JobId == clip.ProviderJobId && proposal.Revision == state.WorkspaceRevision;
        if (protectEnding && current)
        {
            ProtectRetakeEnding(state, clip);
            StartVisualRetry(run, state, clip);
            clip.DirectorRetakeAttempt = clip.RenderAttempt;
            run.Phase = "submit";
            return "The correction failed near the end. Saved the first take and scheduled one retry with closer framing.";
        }
        var action = current && proposal?.Choice is { } choice && options.Contains(choice) ? choice : null;
        if (!current || clip.Continuity is not { Status: "passed", Concerns.Count: 0 } ||
            clip.Continuity.TransitionStatus is "uncertain" or "concerns")
            clip.VisualAccepted = false;
        if (!clip.VisualAccepted)
        {
            var reason = SceneDirectorRecovery.Finding(clip);
            var source = action == null ? "Director" : "Director and Planner";
            if (current && (action == "recheck" || action == null && options.Contains("recheck")))
            {
                clip.VisualRechecks++;
                clip.Boundary = null;
                clip.VisualCues = null;
                run.Phase = "critic";
                SceneDirectorRecovery.Record(state, "director-review", "Recheck the saved take", reason,
                    "Sampling different frames without a new render.", source, state.Current);
                return $"{label} · {reason} Checking another set of frames.";
            }
            if (action != null && action != "escalate")
            {
                var correction = SceneDirectorRecovery.Correction(action);
                if (SceneDirectorRecovery.CurrentTake(clip)?.Findings.GetValueOrDefault(action)?.At is { } seconds)
                    correction = FormattableString.Invariant($"At {seconds:0.##}s, correct {action}. ") + correction;
                var original = clip.RenderAttempt;
                clip.VisualRevisionContext = null;
                clip.TransitionCorrection = correction;
                StartVisualRetry(run, state, clip);
                clip.DirectorRetakeAttempt = clip.RenderAttempt;
                run.Phase = "submit";
                SceneDirectorRecovery.Record(state, "director-review", $"Correct {action} in take {clip.RenderAttempt}",
                    reason, $"Take {original} saved. One corrective render scheduled.", source, state.Current);
                return $"{label} · {reason} {correction}";
            }
            var outcome = !current ? "The recommendation no longer matches this take."
                : clip.DirectorRetakeAttempt != null ? "The corrective take still needs review."
                : options.Count > 0 && action == null ? "No valid model recommendation. No new render started."
                : "Waiting for your choice. No new render started.";
            SceneDirectorRecovery.Record(state, run.Phase, "Keep the take for review", reason, outcome, source, state.Current);
        }
        else if (state.SpeechReviewEnabled && clip.SpeechVerified != true && !Dedicated(state))
        {
            SceneDirectorRecovery.Record(state, run.Phase, "Keep the visuals and pause for dialogue",
                "The picture passed, but the recorded speech could not be verified.",
                "Your audio choice is required.", "Dialogue Supervisor", state.Current);
        }
        else
        {
            SceneDirectorRecovery.Record(state, run.Phase, $"Select take {clip.RenderAttempt}",
                state.SpeechReviewEnabled && !Dedicated(state) ? "The picture and speech checks passed."
                    : "The visual checks passed.",
                state.AudioEnabled ? "Continuing to audio." : "Ready for assembly.", "Director and crew", state.Current);
        }
        return ReviewChecks(run, state, label);
    }

    private static void ProtectRetakeEnding(SceneVideoState state, SceneVideoClip clip)
    {
        // Older reviews may already be waiting for a reply when the host is upgraded.
        if (!clip.ProtectForeground) SceneRetakeComposition.Plan(state, clip);
        var findings = SceneDirectorRecovery.CurrentTake(clip)?.Findings;
        var at = findings?.Where(f => f.Key is "motion" or "photography" or "anatomy" &&
                f.Value.Status == "concerns" && f.Value.At > 0 && f.Value.At < clip.DurationSeconds)
            .Min(f => f.Value.At);
        var timing = at is double seconds
            ? FormattableString.Invariant($" Before {seconds:0.##}s, settle into the closer composition.") : "";
        // Never echo failure descriptions (or arbitrary critic text) as generation instructions.
        var framing = clip.ProtectForeground
            ? SceneRetakeComposition.Blocking(clip.RetakeInstruction!, retry: true)
            : SceneBoundaryGuidance.ProtectEnding;
        clip.RetakeFraming = new(state.NextFilmAnchor != null, framing + timing);
        clip.VisualRevisionContext = null;
        clip.TransitionCorrection = null;
        SceneDirectorRecovery.Record(state, "retake-recovery", "Keep the subject readable through the ending",
            "The visual check found a violation of the requested visibility or contact.",
            state.NextFilmAnchor == null ? "Reframe the end and recheck the new take." :
                "Match the following shot’s light and camera direction without forcing its opening pose. Recheck the new take.",
            index: state.Current);
    }

    private static void StartVisualRetry(AgentRun run, SceneVideoState state, SceneVideoClip target)
    {
        target.ReplacesJobKey = RenderKey(run, state);
        target.VisualRetries++;
        target.RenderAttempt++;
        ResetRender(target);
        target.Continuity = null; target.Speech = null; target.SpeechVerified = null;
        target.Accepted = false; target.VisualAccepted = false; target.SpeechAccepted = false;
        target.AudioDecision = null; target.AudioReviewRequired = false;
        target.VideoUrl = null; target.LastFrameUrl = null; target.Status = "ready";
    }

    private string ContinueProgressingJob(AgentRun run, SceneVideoState state, SceneRenderJob job, string label)
    {
        SceneDirectorRecovery.Record(state, run.Phase, "Extend the wait once",
            "The same job reported fresh progress at its deadline.", "Tracking the original job.",
            "Render agent", state.Current);
        return AcceptJob(run, state, job, label) + " Progress verified. Extending the wait once.";
    }

    private async Task<string> RecheckEndingAsync(AgentRun run, SceneVideoState state, CancellationToken ct)
    {
        var previous = state.Clips[state.Current - 1];
        var key = $"{run.Id}-{state.Current}-{previous.RenderAttempt}";
        if (await UnchangedAsync(run, state, ct) == null) return "Scene Memory changed before the ending check.";
        previous.EndingRechecked = true;
        run.Phase = "prepare";
        SceneVideoEvidence? evidence = null;
        SceneContinuityReport? report = null;
        try
        {
            evidence = await production!.EvidenceAsync(key, true, ct);
            if (evidence.HasValidEnding() && evidence.EndingMotion is not { Consistent: false })
                report = await critic!.InspectEndingAsync(previous.VideoPrompt ?? previous.Prompt, evidence, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { log.LogWarning("Ending check unavailable for run {RunId}", run.Id); }
        ct.ThrowIfCancellationRequested();

        if (report?.Ending is { } ending && ending.Valid())
        {
            if (report.Status != "passed" || report.Concerns.Count != 0)
                ending = ending with { Status = "uncertain" };
            var observation = new AgctorSDK.Core.SceneMemory.SceneBoundaryObservation(previous.ShotId, key,
                DateTimeOffset.UtcNow, report.Model ?? "configured-vision-model", evidence!.Ending!.Seconds, ending,
                evidence.DurationSeconds, evidence.OpeningCamera, evidence.EndingCamera);
            await SaveBoundaryAsync(run.WorkspaceId, observation, ct);
            previous.Boundary = observation;
            if (ending.Status == "observed")
            {
                SceneDirectorRecovery.Record(state, "ending-recheck", "Continue from the observed ending",
                    "The ending frames confirmed the last movement.", "Preparing the next shot.", "Visual Critic", state.Current - 1);
                return "Ending confirmed using the saved take.";
            }
        }

        // An unavailable description is different from a conflicting observation. Cynelo
        // checks the same render receipt and previous take again before using the frame.
        if (previous.Boundary == null && evidence?.HasValidEnding() == true &&
            evidence.EndingMotion is not { Consistent: false } &&
            (report == null || report is { Status: "uncertain", Ending: null, Concerns.Count: 0 }) &&
            CanContinueFromFrame(run, state, previous))
        {
            state.Clips[state.Current].BoundaryBypass = true;
            SceneDirectorRecovery.Record(state, "ending-recheck", "Continue from the saved final frame",
                "The visual check could not describe the ending of the accepted take.",
                "Using the frame and Scene Memory. Movement remains unverified.", "Visual Critic", state.Current - 1);
            return "Continuing from the accepted clip’s saved final frame. Ending movement remains unverified.";
        }

        AskBoundary(run);
        SceneDirectorRecovery.Record(state, "ending-recheck", "Hold the next shot",
            "The last movement is still uncertain.", "Waiting for transition guidance.", "Visual Critic", state.Current - 1);
        return "The ending still needs review.";
    }

    private static bool CanContinueFromFrame(AgentRun run, SceneVideoState state, SceneVideoClip previous)
    {
        if (!previous.Accepted || !previous.VisualAccepted || previous.Status != "completed" ||
            previous.ShotId != $"{run.Id}-{state.Current}" || previous.RenderAttempt < 1 ||
            string.IsNullOrWhiteSpace(previous.ProviderJobId) || previous.PendingTake != null ||
            !HttpSceneVideoRenderer.ValidArtifactUrl(previous.VideoUrl) ||
            !HttpSceneVideoRenderer.ValidArtifactUrl(previous.LastFrameUrl)) return false;
        return previous.Takes.Count == 0 || SceneDirectorRecovery.CurrentTake(previous) is { } take &&
            take.VideoUrl == previous.VideoUrl && take.LastFrameUrl == previous.LastFrameUrl;
    }
}
