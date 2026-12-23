using System.Text.Json;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Utils;
using AgctorSDK.Core.Workflows;
using Microsoft.Extensions.Options;

namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>One bounded, checkpointed transition. External writes use stable identifiers across retries.</summary>
public sealed partial class SceneVideoLoop(IAgentRunStore runs, ISceneMemoryStore memory, ISceneVideoPlanner planner,
    IScenePromptInterpreter interpreter, ISceneVideoRenderer renderer, IOptionsMonitor<SceneVideoOptions> options,
    ILogger<SceneVideoLoop> log, ISceneVideoStoryGateway? stories = null, ISceneVideoProduction? production = null, ISceneVideoCritic? critic = null, ISceneAudioEngineer? audio = null, IGraphBridge? graphBridge = null, AgctorSDK.Host.Services.Stage3DWorkflow.ICynelo3DClient? cynelo3d = null,
    ISceneDirectorAdvisor? directorAdvisor = null)
{
    internal TimeProvider PlanClock { get; init; } = TimeProvider.System;
    // Unwind through the interpreter's model/preview gates at a validated boundary.
    // A continuation uses the normal durable save below and never enters error recovery.
    private sealed class ContinuePlanAtCheckpoint : Exception;

    public static IReadOnlyList<AgentWaitMonitor> WaitMonitors { get; } =
        [new("scene-video", "plan-review", "retry"), new("scene-video", "submit", "retry"), new("scene-video", "poll", "timeout"), new("scene-video", "poll", "retry"), new("scene-video", "critic", "continuity"), new("scene-video", "speech-check", "continuity")];
    /// <summary>Mailbox owner for this run tick — same as <see cref="SceneVideoRoles.Owner"/> (Phase C).</summary>
    public static string Role(AgentRun run) => SceneVideoRoles.Owner(run);
    private static string DescribeStep(string phase) => phase switch {
        "plan" => "Plan the sequence.", "plan-review" => "Check the shot plan.",
        "project" => "Prepare the story’s project.", "initialize" => "Create the story’s memory.",
        "prepare" => "Check the next shot against Scene Memory.", "commit" => "Save the approved shot.",
        "visual-revise" => "Rewrite this clip’s visuals using the review feedback.",
        "reset-render" => "Retire the interrupted attempt while preserving saved clips.",
        "submit" => "Start the approved clip render.", "poll" => "Check the existing render’s progress.",
        "design-plan" => "Arrange the approved set.",
        "color-check" => "Check exposure and color changes.",
        "sound-design" => "Match action and sound cues.",
        "dialogue-sync" => "Check speech against visible mouth movement.",
        "audience-check" => "Check clarity across the sequence.",
        "edit-check" => "Check pacing and cuts.",
        "motion-plan" => "Check paths and contacts.",
        "identity-plan" => "Lock cast and set details.",
        "camera-plan" => "Plan framing and light.",
        "performance-plan" => "Coordinate reactions.",
        "take-select" => "Compare saved takes.",
        "director-review" => "Decide how to proceed from the latest crew checks.",
        "director-advice" => "Recommend a safe response to the crew findings.",
        "ending-recheck" => "Verify the last movement using different frames.",
        "restore-take" => "Restore the chosen take without rendering.",
        "critic" => "Review visual continuity.", "speech-intent" => "Identify the requested spoken language.",
        "clip-cue-sync" => "Locate visual lip-sync and sound cue timestamps.",
        "speech-check" => "Inspect the speech and language.", "narration-plan" => "Prepare narration for approval.",
        "speech-repair" => "Prepare vocal removal or Scene Memory ADR.",
        "clip-audio-plan" => "Plan this clip’s audio on the shared timeline.",
        "clip-audio-process" => "Prepare this clip’s improved audio.",
        "clip-audio-check" => "Check the prepared clip audio.",
        "clip-audio-decision" => "Request approval of this clip’s improved audio.",
        "audio-edit" => "Apply your audio instruction to the timeline and tracks.",
        "audio-plan" => "Plan the story soundtrack.", "audio-process" => "Prepare the audio tracks.",
        "audio-review" => "Review the sound and speech evidence.", "audio-decision" => "Request an audio choice.",
        "finish" => "Assemble the approved film.", "remember-retake" => "Save the replacement instruction for this shot.",
        _ => "Continue the current step."
    };
    public static SceneVideoState State(AgentRun run) => run.State.Deserialize<SceneVideoState>()!;
    public static string RenderKey(AgentRun run, SceneVideoState state) => $"{run.Id}-{state.Current + 1}-{state.Clips[state.Current].RenderAttempt}";
    /// <summary>Continue prefers the playback-final previous clip (New mix) unless the caller asked for original.</summary>
    public static string ContinuityMedia(SceneVideoState state) =>
        state.Input.ContinuityMedia ?? (state.Input.StoryMode == "continue" ? "final" : "original");
    /// <summary>Film slot for this run clip when replace-at-slot was requested; otherwise null (append).</summary>
    public static int? FilmSlot(SceneVideoState state) =>
        state.Input.ReplaceClipIndex is { } slot ? slot + state.Current : null;
    private static int ActiveClipIndex(SceneVideoState state) =>
        state.Clips.Count == 0 ? 0 : Math.Clamp(state.Current, 0, state.Clips.Count - 1);
    private static int? ClipFilmSlot(SceneVideoState state, int clipIndex) =>
        state.Input.ReplaceClipIndex is { } slot
            ? slot + clipIndex
            : string.Equals(state.Input.StoryMode, "continue", StringComparison.OrdinalIgnoreCase)
                ? null
                : clipIndex + 1;
    public async Task StepAsync(AgentRunLease lease, CancellationToken ct)
    {
        var run = lease.Run; var state = State(run); var role = Role(run);
        if (state.UsesRuntimeDefaultModel)
        {
            var liveDefault = AgctorSDK.Core.Ollama.OllamaRuntimeConfiguration.GetDefaultModel();
            if (!string.IsNullOrWhiteSpace(liveDefault))
                state.Model = liveDefault;
        }
        // Trace role matches the mailbox owner (Director never owns audio tools).
        using var trace = SceneVideoTrace.Begin(runs, lease, role, log);
        if (state.Current < state.Clips.Count && state.Clips[state.Current] is { ChecksVersion: 0 } legacy &&
            (run.Phase == "speech-check" || run.Question?.Kind == "speech-review")) {
            // Before independent checks, reaching speech review proved visual approval.
            legacy.VisualAccepted = true; legacy.ChecksVersion = 1;
        }
        if (run.Status == "waiting" && run.Reply == null)
        {
            await ObserveWaitingAsync(lease, state, ct);
            return;
        }
        if (graphBridge != null)
        {
            var envelopes = await graphBridge.ConsumeInboxAsync(run.Id, ct);
            foreach (var env in envelopes)
            {
                run.PeerRunId ??= env.FromRunId;
                run.PeerScenarioId ??= env.FromScenarioId;
            }
        }
        run.Status = "running"; run.DueAt = DateTimeOffset.UtcNow;
        var polling = run.Reply == null && run.Phase == "poll";
        var dispatchedPhase = run.Phase; var exchangeId = Guid.NewGuid().ToString("N");
        var index = dispatchedPhase == "plan-review" ? state.ReviewIndex : state.Current;
        var slotAtDispatch = state.Input != null && index >= 0 && index < state.Clips.Count
            ? ClipFilmSlot(state, index) : null;
        var operation = DescribeStep(dispatchedPhase);
        await runs.ActivityAsync(lease, "Director", $"Routing to {role}: {DescribeStep(run.Phase)}", ct,
            role == "Director" ? null : new("Director", role, dispatchedPhase, exchangeId, Operation: operation, Outcome: "started",
                Brief: SceneExchangeBrief.Request(dispatchedPhase, slotAtDispatch, state, run.Reply != null, operation)));
        string summary;
        try
        {
            if (run.Reply != null)
            {
                state.RecentPhaseKeys.Clear();
                state.LastFailureSignature = null;
                state.RepeatedFailureCount = 0;
                state.WaitingObserveFailures = 0;
                summary = await ResumeAsync(run, state, ct);
            }
            else
            {
                summary = await AdvanceAsync(run, state, ct);
            }
            run.Failures = 0;
            state.ServiceDeferrals = 0;
            state.DeferredPhase = null;
            state.LastFailureSignature = null;
            state.RepeatedFailureCount = 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (ContinuePlanAtCheckpoint) when (run.Phase == "plan-review" && state.PlanCheckpoint != null)
        {
            ct.ThrowIfCancellationRequested();
            var shot = state.PlanCheckpoint;
            var slot = ClipFilmSlot(state, state.ReviewIndex) ?? state.ReviewIndex + 1;
            var next = shot.PendingCoverage != null ? "the completeness check"
                : shot.NextPart == shot.Parts?.Count ? "the final continuity check" : "the next section";
            state.PlanRecovery = null;
            state.PlanProblem = null;
            run.DueAt = DateTimeOffset.UtcNow;
            summary = $"Clip {slot} · Progress saved. Continuing automatically with {next}.";
        }
        catch (SceneRenderInterventionException ex) when (run.Reply == null && run.Phase == "submit" &&
            SceneDirectorRecovery.CanDirect(state) && ex.Code is "submission_uncertain" or "interrupted_render" or "recovery_uncertain")
        {
            // A submission may have succeeded. Only read the receipt for this exact key.
            var clip = state.Clips[state.Current];
            clip.SubmittedAt ??= DateTimeOffset.UtcNow;
            run.Phase = "poll";
            run.DueAt = DateTimeOffset.UtcNow.AddSeconds(3);
            summary = "Checking the existing render before taking any further action.";
            SceneDirectorRecovery.Record(state, "submit", "Look up the original job",
                "The studio could not confirm the submission.", "Checking the saved key without submitting again.",
                "Render agent", state.Current);
        }
        catch (Exception ex) when (run.Reply == null && CanDefer(run, state, ex))
        {
            // The studio owns submission receipts. Do not advance the attempt or change the request key.
            state.DeferredPhase = run.Phase;
            state.ServiceDeferrals++;
            var delay = Math.Min(45, 3 * (1 << Math.Min(4, state.ServiceDeferrals - 1))) + Random.Shared.Next(3);
            run.DueAt = DateTimeOffset.UtcNow.AddSeconds(delay);
            summary = $"The studio is temporarily unavailable. Retrying the same step in {delay}s ({state.ServiceDeferrals}/8).";
            SceneDirectorRecovery.Record(state, run.Phase, "Retry the same step",
                "The studio is temporarily unavailable.", $"Retry {state.ServiceDeferrals} of 8 scheduled in {delay}s.",
                role, run.Phase is "submit" or "poll" or "clip-audio-process" ? index : null);
            log.LogInformation("Deferring {RunId}/{Phase} by {Delay}s without changing attempts", run.Id, run.Phase, delay);
        }
        catch (PlannerRequestException ex)
        {
            run.Failures++;
            var limit = Math.Clamp(state.MaxAttempts, 1, 5);
            var target = FilmSlot(state) is { } slot ? $"Clip {slot}" : "Video";
            var step = run.Phase == "visual-revise" ? "visual revision" : "planning";
            summary = $"{target} {step} paused. {ex.Message}";
            log.LogWarning("Scene video run {RunId} during {Phase}: {Code}", run.Id, run.Phase, ex.Code);
            if (ex.Transient && run.Failures < limit)
            {
                summary += $" Retrying automatically ({run.Failures}/{limit}).";
                SceneDirectorRecovery.Record(state, run.Phase, $"Retry {step}",
                    "The planning service is temporarily unavailable.", $"Retry scheduled after attempt {run.Failures} of {limit}.",
                    "Planner", run.Phase == "visual-revise" ? state.Current : null);
                run.DueAt = DateTimeOffset.UtcNow.AddSeconds(Math.Pow(2, run.Failures));
            }
            else
            {
                summary += " Your saved clips are unchanged.";
                Ask(run, "retry", summary, [new("retry", $"Retry {step}"), new("cancel", "Stop here")], ex.Code);
            }
        }
        catch (SceneRenderInterventionException ex) when (run.Phase == "finish" &&
            state.VerifiedMixHash != null && ex.Code is "audio_changed" or "mix_verification_failed")
        {
            // Never keep retrying delivery with a stale approval or silently downgrade to another mix.
            state.VerifiedMixHash = state.AudioChoice = null;
            state.AudioDraft = null;
            state.AudioReview = null;
            state.DeliveryCheck = ex.Code == "audio_changed"
                ? "The film or soundtrack changed after review."
                : "The export has no audible full-length soundtrack.";
            summary = state.DeliveryCheck + " Your approved shots are saved.";
            SceneDirectorRecovery.Record(state, "finish", "Withdraw export approval",
                state.DeliveryCheck, "The saved shots are safe. Review the current mix.", "Audio Engineer");
            run.Phase = "audio-decision";
            Ask(run, "audio-review", summary, [new("retry", "Check the current mix"),
                new("original", "Keep original audio"), new("cancel", "Stop here")], ex.Code);
        }
        catch (SceneRenderInterventionException ex)
        {
            log.LogWarning("Scene video run {RunId} paused for intervention during {Phase}: code={InterventionCode}",
                run.Id, run.Phase, ex.Code ?? "(none)");
            summary = ex.Message;
            SceneDirectorRecovery.Record(state, run.Phase, "Pause for studio review",
                ex.Code switch
                {
                    "job_identity_changed" => "The studio returned a different job for the saved key.",
                    "film_changed" or "changed_prompt" or "wrong_previous" => "The saved film or shot changed.",
                    "recovery_cancelled" => "The render was cancelled in the studio.",
                    _ => "The studio could not verify this step."
                }, "Waiting for your choice.", role, run.Phase is "submit" or "poll" ? index : null);
            Ask(run, "retry", summary, RecoveryChoices(run, state), ex.Code);
        }
        catch (ScenePromptInterpretationException ex) when (run.Phase == "plan-review")
        {
            ct.ThrowIfCancellationRequested();
            run.Failures++;
            var problem = state.PlanProblem = ScenePlanProblem.From(state.ReviewIndex, ex);
            var slot = ClipFilmSlot(state, state.ReviewIndex) ?? state.ReviewIndex + 1;
            var transient = problem.Code is "section_timeout" or "continuity_timeout" or "preview_timeout" or "queue_timeout" or "model_unavailable";
            var limit = Math.Clamp(state.MaxAttempts, 1, 3) - 1;
            log.LogWarning("Shot check interrupted for {RunId}, clip {Slot}, issue {Issue}, failure {Attempt}",
                run.Id, slot, problem.Code ?? "validation", run.Failures);
            if (transient && run.Failures <= limit && run.Reply == null)
            {
                var checkpoint = state.PlanCheckpoint;
                var delay = run.Failures == 1 ? 5 : 20;
                run.DueAt = DateTimeOffset.UtcNow.AddSeconds(delay);
                var step = problem.Code == "continuity_timeout" || checkpoint?.Parts is { Count: > 0 } parts && checkpoint.NextPart == parts.Count
                    ? "continuity" : checkpoint?.PendingCoverage != null ? "coverage"
                    : problem.Code == "queue_timeout" ? "queue" : "section";
                state.PlanRecovery = new(slot, run.Failures, limit, step, checkpoint?.NextPart ?? 0,
                    checkpoint?.Parts?.Count ?? 0, run.DueAt);
                SceneDirectorRecovery.Record(state, run.Phase, "Resume the interrupted scene check",
                    problem.Issues[0], $"Retry {run.Failures} of {limit} scheduled with checked sections saved.",
                    "Planner", state.ReviewIndex);
                summary = $"Clip {slot} · {problem.Issues[0]} Automatic retry {run.Failures} of {limit} in {delay}s. Checked work is saved.";
            }
            else
            {
                state.PlanRecovery = null;
                var reason = problem.Code is "model_unavailable" or "model_rejected" ? problem.Issues[0] :
                    transient ? "The scene check took too long and reached its time limit." :
                    $"{FailureReason(ex)}. {string.Join(" ", problem.Issues)}";
                var attempts = transient && limit > 0 ? $" Tried {run.Failures} times." : "";
                summary = $"Clip {slot} · {reason}{attempts} Earlier shots and narration are saved.";
                Ask(run, "planning-retry", summary, PlanningChoicesFor(run, problem), problem.Code);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Scene video run {RunId} failed during {Phase}", run.Id, run.Phase);
            run.Failures++;
            // Never expose upstream response bodies, URLs or credentials in the public activity feed.
            var reason = FailureReason(ex);
            var sig = $"{run.Phase}:{ex.GetType().Name}:{reason}";
            if (string.Equals(state.LastFailureSignature, sig, StringComparison.Ordinal))
                state.RepeatedFailureCount++;
            else
            {
                state.LastFailureSignature = sig;
                state.RepeatedFailureCount = 1;
            }
            var maxAttempts = Math.Clamp(state.MaxAttempts, 1, 5);
            var deterministicRepeat = state.RepeatedFailureCount >= 2
                && ex is ArgumentException or JsonException or NotSupportedException;
            summary = $"{reason} (Attempt {run.Failures}/{maxAttempts}.)";
            if (run.Failures >= maxAttempts || deterministicRepeat)
                Ask(run, "retry", summary + (run.Phase is "submit" or "poll" ? " Your saved work is preserved. Reconnect and retry, or start this clip over if recovery remains blocked." : " Your saved work is preserved. Retry this step when ready."), RecoveryChoices(run, state), deterministicRepeat ? "repeated_error" : null);
            else run.DueAt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(30, Math.Pow(2, run.Failures)));
        }
        run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, role, polling && run.Status == "running" ? "observation" : run.Status,
            run.Status == "waiting" ? run.Question?.Prompt ?? summary : summary, ct, role == "Director" ? null :
                new(role, "Director", dispatchedPhase, exchangeId,
                    Brief: SceneExchangeBrief.Reply(dispatchedPhase, slotAtDispatch, index, state, run)));
    }

    private const string RetryCheckLabel = "Retry failed check · keep checked sections";

    // Compatibility only for the stock prompts emitted by the old empty Replace form.
    // Never reinterpret creator direction, a resized/open slot, or work that reached submission.
    private static bool IsDefaultReplacement(SceneVideoState state)
    {
        var input = state.Input;
        if (!state.ProductionEnabled || state.Retake != null || input.RetakeId != null || !input.ReviewPlan ||
            input.StoryMode != "continue" || input.KeepLaterClips != true || input.ReplaceClipIndex is not { } slot ||
            state.FilmClipCount is not { } count || slot < 1 || slot > count || state.Current != 0 ||
            state.ProjectId == null || input.ProjectId != state.ProjectId || input.ClipSeconds != input.TotalSeconds ||
            state.PlanReviewed || state.ReviewIndex != 0 || !string.IsNullOrWhiteSpace(state.Clarifications) ||
            state.HumanNotes.Any(note => note != RetryCheckLabel) || input.AudioModel != null ||
            input.ContinuityMedia != null || input.NarrationMode != "native" || input.SpeechLanguage != null ||
            input.Stage3DStageId != null || input.PeerStage3DRunId != null || input.References is { Count: > 0 } ||
            state.Clips is not ([] or [{ Status: "planned", Preview: null, VideoUrl: null, RenderAttempt: 1,
                SubmittedAt: null, ProviderJobId: null }])) return false;
        var template = slot == count ? "Continue this story at this shot using Scene Memory."
            : slot == 1 ? "Replace clip 1 so it leads smoothly into clip 2 using Scene Memory."
            : $"Replace clip {slot} so it bridges smoothly from clip {slot - 1} into clip {slot + 1} using Scene Memory.";
        return input.Prompt == template;
    }

    private static string ResolveSavedRetake(AgentRun run, SceneVideoState state)
    {
        ClearPlanRecovery(state);
        state.ResolvingSavedRetake = true;
        run.Phase = "project";
        return $"Verifying the saved take for clip {state.Input.ReplaceClipIndex} without replanning the film.";
    }

    private static bool CanDefer(AgentRun run, SceneVideoState state, Exception ex)
    {
        if (state.Input.DirectorMode != true && state.Input.RetakeId == null && !state.ResolvingSavedRetake) return false;
        if (state.ServiceDeferrals >= 8 || run.Phase is not ("project" or "submit" or "poll" or "finish"
            or "audio-process" or "clip-audio-process")) return false;
        return ex switch
        {
            SceneRenderInterventionException { Code: "renderer_busy" or "recovery_pending" or "comfyui_unavailable" } => true,
            HttpRequestException http => http.StatusCode == null || (int)http.StatusCode is 408 or 429 or 502 or 503 or 504,
            TimeoutException or OperationCanceledException => true,
            _ => false
        };
    }

    // Map validated categories to public copy. Model output and transport exception text are untrusted.
    private static string FailureReason(Exception error) => error switch
    {
        ScenePromptInterpretationException interpretation when interpretation.Attempts.SelectMany(a => a.Issues)
            .Any(i => i.Code.EndsWith("timeout", StringComparison.Ordinal)) =>
            "The scene model took too long to check the plan",
        ScenePromptInterpretationException interpretation when interpretation.Attempts.LastOrDefault()?.Issues
            .Any(i => i.Code == "invalid_participants") == true =>
            "The scene model could not link an action or sound to a valid participant after correction attempts",
        ScenePromptInterpretationException => "The scene model returned an inconsistent plan after correction attempts",
        ScenePromptValidationException => "Scene Memory could not validate the saved shot’s identities or relationships",
        SceneVideoPlanException => "The scene planner could not match the requested clip count after correction attempts",
        HttpRequestException => "The required service could not be reached or returned an error",
        TimeoutException or OperationCanceledException => "The current step took too long to respond",
        _ => "The current step could not be completed safely"
    };

    private async Task<string> AdvanceAsync(AgentRun run, SceneVideoState state, CancellationToken ct)
    {
        if (run.Phase != "poll" && state.DeferredPhase != run.Phase && ++run.Steps > 512)
        { run.Status = "failed"; return "The workflow reached its step limit. Completed clips remain available."; }
        if (run.Phase != "poll" && state.DeferredPhase != run.Phase && DetectPhaseLoop(state, run.Phase))
        {
            log.LogWarning("Scene video run {RunId} broke out of a repeated phase loop during {Phase}", run.Id, run.Phase);
            state.RecentPhaseKeys.Clear();
            Ask(run, "retry",
                "This workflow step repeated without making progress. Your saved work is preserved. Retry this step, adjust your instructions, or stop here.",
                RecoveryChoices(run, state), "loop_detected");
            return run.Question!.Prompt;
        }
        if (run.Phase == "review-wait")
        {
            // review-wait only holds a decision under the Director mailbox. Return after
            // switching to narration-plan so the Audio Engineer mailbox runs the script step.
            if (state.NarrationReturnPhase != null)
            {
                run.Phase = "narration-plan";
                return "Returning to the narration script.";
            }
            return ReviewChecks(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}");
        }
        var audioKeys = state.Clips.Select((c, i) => $"{run.Id}-{i + 1}-{c.RenderAttempt}").ToArray();
        if (run.Phase == "clip-cue-sync")
        {
            var cueClip = state.Clips[state.Current];
            await InspectVisualCuesAsync(run, state, cueClip, ct);
            run.Phase = "clip-audio-plan";
            return cueClip.VisualCues is { Cues.Count: > 0 }
                ? $"Visual critic identified {cueClip.VisualCues.Cues.Count} timestamped cue(s) for Audio Engineer alignment."
                : "Visual cue timing check completed. Handing off to Audio Engineer.";
        }
        if (run.Phase == "audio-edit")
        {
            var pending = state.PendingAudioInstruction;
            state.PendingAudioInstruction = null;
            if (pending == null)
            {
                run.Phase = "audio-plan";
                return "Continuing audio preparation.";
            }
            var isAllClips = pending.Scope == "all-clips";
            string[] removeTrackKinds = pending.Action switch
            {
                "remove-all-audio" => ["audio", "speech"],
                "remove-speech" => ["speech"],
                "remove-background" => ["audio"],
                _ => []
            };
            var activeIdx = ActiveClipIndex(state);
            var targetSlot = isAllClips ? null : ClipFilmSlot(state, activeIdx);
            if (removeTrackKinds.Length > 0 && !string.IsNullOrWhiteSpace(state.ProjectId))
            {
                await production!.SyncTimelineAsync(run.Id,
                    new(state.ProjectId!, targetSlot, [], ReplaceClipCues: true, RenderMix: false,
                        RemoveTrackKinds: removeTrackKinds, ClearAllClips: isAllClips), ct);
            }
            var targetClips = isAllClips
                ? state.Clips
                : (state.Clips.Count > 0 ? [state.Clips[activeIdx]] : new List<SceneVideoClip>());
            foreach (var editClip in targetClips)
            {
                if (pending.Action == "remove-all-audio")
                {
                    editClip.MuteAllAudio = true;
                    editClip.StripOriginalVocals = true;
                    editClip.RemoveBackgroundAudio = true;
                    editClip.NarrationText = "";
                    editClip.AudioDecision = "silent";
                    editClip.SpeechAccepted = true;
                    editClip.KeepOriginalAudio = false;
                    editClip.ApprovedAudioVersion = null;
                    editClip.AudioPreview = null;
                    editClip.AudioPreviewReview = null;
                    editClip.TimelineCues = null;
                }
                else if (pending.Action == "remove-speech")
                {
                    editClip.StripOriginalVocals = true;
                    editClip.NarrationText = "";
                    if (editClip.RemoveBackgroundAudio || state.BackgroundMusic == "none")
                        editClip.MuteAllAudio = true;
                    editClip.AudioDecision = editClip.MuteAllAudio ? "silent" : "strip-vocals";
                    editClip.SpeechDiagnosis = "repaired-vocal-strip";
                    editClip.SpeechAccepted = true;
                    editClip.KeepOriginalAudio = false;
                    editClip.ApprovedAudioVersion = null;
                    editClip.AudioPreview = null;
                    editClip.AudioPreviewReview = null;
                    if (editClip.TimelineCues != null)
                        editClip.TimelineCues = editClip.TimelineCues with
                        {
                            Cues = editClip.TimelineCues.Cues.Where(c => !string.Equals(c.TrackKind, "speech", StringComparison.OrdinalIgnoreCase)).ToArray()
                        };
                }
                else if (pending.Action == "remove-background")
                {
                    editClip.RemoveBackgroundAudio = true;
                    if (editClip.StripOriginalVocals)
                    {
                        editClip.MuteAllAudio = true;
                        editClip.AudioDecision = "silent";
                    }
                    else if (!Dedicated(state))
                    {
                        editClip.AudioDecision = "remove-background";
                        editClip.SpeechAccepted = true;
                    }
                    editClip.KeepOriginalAudio = false;
                    editClip.ApprovedAudioVersion = null;
                    editClip.AudioPreview = null;
                    editClip.AudioPreviewReview = null;
                    if (editClip.TimelineCues != null)
                        editClip.TimelineCues = editClip.TimelineCues with
                        {
                            Cues = editClip.TimelineCues.Cues.Where(c => !string.Equals(c.TrackKind, "audio", StringComparison.OrdinalIgnoreCase)).ToArray()
                        };
                }
            }
            if (pending.Action == "remove-all-audio" && isAllClips)
            {
                state.SilenceAllAudio = true;
                state.BackgroundMusic = "none";
                state.MusicContinuity = false;
            }
            else if (pending.Action == "remove-background" && isAllClips)
            {
                state.BackgroundMusic = "none";
                state.MusicContinuity = false;
            }
            state.AudioPlan = null;
            state.AudioDraft = null;
            state.AudioReview = null;
            run.Phase = pending.ReturnKind == "audio-review" ? "audio-plan" : "clip-audio-plan";
            return $"Audio Engineer updated the audio tracks: {pending.Summary} Preparing updated audio for your review.";
        }
        if (run.Phase is "clip-audio-plan" or "audio-plan")
        {
            var isClipSilent = run.Phase == "clip-audio-plan" && state.Current < state.Clips.Count && state.Clips[state.Current].MuteAllAudio;
            var isContinueRun = string.Equals(state.Input.StoryMode, "continue", StringComparison.OrdinalIgnoreCase);
            if (state.SilenceAllAudio || (isClipSilent && !isContinueRun && state.Current == 0))
                state.AudioPlan ??= new(false, "All audio tracks removed at creator request.");
            else
                state.AudioPlan ??= await audio!.PlanAsync(SceneDirectorPolicy.SharedMix(state)
                    ? SceneDirectorPolicy.Brief(state) : System.Text.Json.JsonSerializer.Serialize(new { story = state.Input.Prompt, clarifications = state.Clarifications, previousContinuousMusic = state.PreviousContinuousMusic }), state.Model, ct);
            if (run.Phase == "clip-audio-plan" && state.Current < state.Clips.Count)
            {
                var activeClip = state.Clips[state.Current];
                if (state.SilenceAllAudio || activeClip.MuteAllAudio)
                {
                    activeClip.TimelineCues = null;
                }
                else
                {
                    var prevMusic = state.Current > 0
                        ? state.Clips[state.Current - 1].TimelineCues?.Cues
                            .FirstOrDefault(c => c.TrackKind == "audio" && c.TrackIndex == 1 &&
                                (string.Equals(c.Kind, "music", StringComparison.OrdinalIgnoreCase) || string.Equals(c.Kind, "original-bed", StringComparison.OrdinalIgnoreCase)))
                        : null;
                    var prevMusicDesc = prevMusic == null ? null : (!string.IsNullOrWhiteSpace(prevMusic.Prompt) ? prevMusic.Prompt : prevMusic.Label);
                    var arranged = await audio!.ArrangeTimelineAsync(state.Input.Prompt, activeClip.Prompt, activeClip.DurationSeconds,
                        activeClip.VisualCues, activeClip.Speech, state.Model, ct,
                        activeClip.StripOriginalVocals ? null : activeClip.ExpectedSpeechText,
                        previousMusicDescription: prevMusicDesc,
                        continuousMusic: !activeClip.RemoveBackgroundAudio && state.BackgroundMusic != "none" && (state.MusicContinuity ?? state.AudioPlan.ContinuousMusic));
                    if (arranged is { Cues.Count: > 0 })
                    {
                        var filtered = arranged.Cues
                            .Where(c => !(activeClip.StripOriginalVocals && string.Equals(c.TrackKind, "speech", StringComparison.OrdinalIgnoreCase)))
                            .Where(c => !((activeClip.RemoveBackgroundAudio || state.BackgroundMusic == "none") && string.Equals(c.TrackKind, "audio", StringComparison.OrdinalIgnoreCase)))
                            .ToArray();
                        activeClip.TimelineCues = filtered.Length > 0 ? arranged with { Cues = filtered } : null;
                    }
                }
            }
            var planCount = run.Phase == "clip-audio-plan" ? state.Current + 1 : state.Clips.Count;
            var plannedClips = state.Clips.Take(planCount).ToArray();
            var clipAudioModes = plannedClips.Select(c =>
                state.SilenceAllAudio || c.MuteAllAudio || (c.StripOriginalVocals && (c.RemoveBackgroundAudio || state.BackgroundMusic == "none")) ? "silent"
                : c.StripOriginalVocals ? "strip-vocals"
                : c.RemoveBackgroundAudio || state.BackgroundMusic == "none" ? "remove-background"
                : "default").ToArray();
            var hasExplicitModes = clipAudioModes.Any(m => m != "default");
            var hasVocalStrip = plannedClips.Any(c => c.StripOriginalVocals && !c.MuteAllAudio && !state.SilenceAllAudio);
            var approved = state.Clips.Select((c,i) => new { Clip = c, Number = i + 1 }).Where(c => c.Clip.ApprovedAudioVersion != null).Select(c => new SceneAudioApproval(c.Number, c.Clip.ApprovedAudioVersion!)).ToArray();
            var silentAll = state.SilenceAllAudio;
            var bgMusic = silentAll || state.BackgroundMusic == "none" ? "none" : state.BackgroundMusic == "matching" ? "matching" : null;
            var continuous = !silentAll && state.BackgroundMusic != "none" && (state.MusicContinuity ?? state.AudioPlan.ContinuousMusic);
            state.AudioPlan = state.AudioPlan with { Mix = state.Mix, MusicProfile = state.MusicProfile == "close" ? null : state.MusicProfile, ContinuousMusic = continuous, Separator = state.Input.AudioModel ?? "roformer",
                BackgroundMusic = bgMusic,
                SilenceAll = silentAll,
                ClipAudioModes = hasExplicitModes ? clipAudioModes : null,
                Narration = !silentAll && (Dedicated(state) || hasVocalStrip) ? await NarrationPlanAsync(run, state, ct) : null,
                Approved = approved.Length == 0 ? null : approved };
            run.Phase = run.Phase == "clip-audio-plan" ? "clip-audio-process" : "audio-process";
            return silentAll
                ? "Audio plan updated to remove all audio tracks. Preparing silent audio; original clips are preserved."
                : "The audio plan is ready. Preparing a shared soundtrack; original clips are preserved.";
        }
        if (run.Phase == "clip-audio-process")
        {
            var previewClip = state.Clips[state.Current];
            if (SceneDirectorPolicy.SharedMix(state))
            {
                // The Audio Engineer saves each shot's timed cues, then mixes the film once.
                // No repeated separation and encoding of every prefix of the sequence.
                var slot = SceneDirectorPolicy.FirstSlot(state) + state.Current;
                if (previewClip.TimelineCues is { Cues.Count: > 0 } timeline)
                    await production!.SyncRequiredTimelineAsync(run.Id, new(state.ProjectId!, slot, timeline.Cues,
                        ReplaceClipCues: true, RenderMix: false), ct);
                previewClip.TimelinePrepared = true;
                return AdvanceClip(run, state, $"Clip {slot}") + " Timing saved for the shared mix.";
            }
            previewClip.AudioPreview = await production!.PrepareClipAudioAsync(run.Id, state.ProjectId!, audioKeys.Take(state.Current + 1).ToArray(), state.AudioPlan!, ct,
                state.Input.ReplaceClipIndex, ContinuityMedia(state), state.Input.KeepLaterClips);
            if (previewClip.AudioPreview.ImprovedAvailable && string.IsNullOrWhiteSpace(previewClip.AudioPreview.PreviewVersion))
                throw new InvalidOperationException("Missing immutable audio preview version.");
            if (previewClip.TimelineCues is { Cues.Count: > 0 } && !string.IsNullOrWhiteSpace(state.ProjectId))
            {
                var slot = FilmSlot(state) ?? (state.Current + 1);
                await production.SyncTimelineAsync(run.Id, new(state.ProjectId!, slot, previewClip.TimelineCues.Cues, ReplaceClipCues: true, RenderMix: false), ct);
            }
            run.Phase = "clip-audio-check";
            return previewClip.AudioPreview.Summary;
        }
        if (run.Phase == "clip-audio-check")
        {
            var previewClip = state.Clips[state.Current];
            previewClip.AudioPreviewReview = await audio!.ReviewAsync(state.Input.Prompt, state.Model, previewClip.AudioPreview!, ct);
            run.Phase = "clip-audio-decision";
            return "The Audio Engineer checked this clip’s prepared mix. " + previewClip.AudioPreviewReview.Summary;
        }
        if (run.Phase == "clip-audio-decision")
        {
            var previewClip = state.Clips[state.Current];
            var improvedAvailable = previewClip.AudioPreview?.ImprovedAvailable == true;
            var choices = new List<AgentChoice>();
            if (improvedAvailable) choices.Add(new("approve", "Approve improved audio & continue"));
            choices.Add(new("retry", "Retry audio only"));
            choices.Add(new("keep-original", "Keep original audio & continue"));
            if (Dedicated(state) && improvedAvailable)
            {
                choices.Add(new("balance", "Adjust speech and music balance"));
                choices.Add(new("music", "Change background music · keep narration"));
            }
            if (Dedicated(state)) choices.Add(new("narration", "Revise narration · keep video"));
            var unavailablePrompt = Dedicated(state)
                ? "This clip’s improved audio could not be prepared or verified. Your video is safe. Review Audio check details below, then retry audio, keep original audio & continue, or revise the narration."
                : "This clip’s improved audio could not be prepared or verified. Your video is safe. Review Audio check details below, then retry audio or keep original audio & continue.";
            Ask(run, "clip-audio-review", improvedAvailable
                ? "Listen to this clip with its prepared speech and soundtrack. Approving saves this mix for the finished film. The next clip waits for your choice."
                : unavailablePrompt, choices);
            return "Waiting for your clip audio review.";
        }
        if (run.Phase == "audio-process")
        {
            state.AudioDraft = await production!.PrepareAudioAsync(run.Id, state.ProjectId!, audioKeys, state.AudioPlan!, ct,
                state.Input.ReplaceClipIndex, ContinuityMedia(state), state.Input.KeepLaterClips);
            state.AudioReview = null;
            state.DeliveryCheck = state.VerifiedMixHash = null;
            state.AudioReviewAttempts = 0;
            run.Phase = "audio-review";
            return "The soundtrack is ready for the Audio Engineer’s checks.";
        }
        if (run.Phase == "audio-review")
        {
            var shared = SceneDirectorPolicy.SharedMix(state);
            state.AudioReview = await audio!.ReviewAsync(shared ? SceneDirectorPolicy.Brief(state) : state.Input.Prompt,
                state.Model, state.AudioDraft!, ct);
            state.AudioReviewAttempts++;
            if (shared && state.AudioDraft!.ImprovedAvailable && state.AudioReview.Status == "uncertain" && state.AudioReviewAttempts == 1)
            {
                run.DueAt = DateTimeOffset.UtcNow.AddSeconds(3);
                SceneDirectorRecovery.Record(state, run.Phase, "Check the same mix again",
                    "The first audio review was inconclusive.", "Reusing the saved mix.", "Audio Engineer");
                return "Rechecking the saved audio evidence without rebuilding the mix.";
            }
            run.Phase = "audio-decision";
            return "Audio Engineer returned its inspection to the Director. " + state.AudioReview.Summary;
        }
        if (run.Phase == "audio-decision")
        {
            if (SceneDirectorPolicy.SharedMix(state))
            {
                state.DeliveryCheck = SceneDirectorPolicy.Concern(state);
                if (state.DeliveryCheck == null)
                {
                    state.VerifiedMixHash = state.AudioDraft!.MixHash;
                    state.AudioChoice = "improved";
                    SceneDirectorRecovery.Record(state, run.Phase, "Use the reviewed soundtrack",
                        "The crew cleared the shots, dialogue and measured audio levels.", "Version locked for export.", "Audio Engineer");
                    run.Phase = "finish";
                    return "The Director cleared the reviewed shots and measured soundtrack for delivery.";
                }
            }
            SceneDirectorRecovery.Record(state, run.Phase, "Pause for an audio decision",
                state.DeliveryCheck ?? "The soundtrack requires your approval.", "Waiting for your choice.", "Audio Engineer");
            var choices = new List<AgentChoice>();
            if (state.AudioDraft!.ImprovedAvailable) choices.Add(new("improved", "Use improved audio"));
            choices.Add(new("original", "Keep original audio"));
            choices.Add(new("retry", "Check audio again"));
            if (Dedicated(state) && state.Clips.Any(c => c.ApprovedAudioVersion == null)) choices.Add(new("narration", "Revise narration · keep video"));
            Ask(run, "audio-review", state.DeliveryCheck != null
                ? state.DeliveryCheck + " Listen to the saved audio before choosing a version."
                : state.AudioDraft.ImprovedAvailable
                ? (state.SilenceAllAudio
                    ? "All audio tracks were removed as requested. Preview the silent result and choose Use improved audio to finish, or Keep original audio."
                    : state.Clips.Any(c => c.MuteAllAudio)
                        ? "Audio tracks for this clip were removed as requested while preserving earlier clips. Preview the result and choose Use improved audio to finish, or Keep original audio."
                        : "Compare the original and improved audio, then choose what sounds best. Music separation can affect background sounds.")
                : "Audio improvement was unavailable. Your original video is safe. Retry the audio step or keep the original.", choices);
            return "The Director is waiting for your audio choice.";
        }
        if (run.Phase == "speech-repair")
        {
            var repairClip = state.Clips[state.Current];
            if (repairClip.StripOriginalVocals || repairClip.SpeechDiagnosis == "hallucinated-speech")
            {
                repairClip.StripOriginalVocals = true;
                repairClip.NarrationText = "";
                repairClip.AudioDecision = "strip-vocals";
                repairClip.SpeechDiagnosis = "repaired-vocal-strip";
                repairClip.SpeechAccepted = true;
                repairClip.AudioPreview = null;
                repairClip.AudioPreviewReview = null;
                run.Phase = "clip-audio-plan";
                return "Voice Actor scheduled hallucinated-vocal removal. Audio Engineer will preserve the video and clean background bed.";
            }
            // ADR voice replacement grounded directly in Scene Memory's expected dialogue (no paraphrase).
            var expectedLine = !string.IsNullOrWhiteSpace(repairClip.ExpectedSpeechText)
                ? repairClip.ExpectedSpeechText!.Trim()
                : SceneSpeechTextReview.Expected(repairClip);
            if (!string.IsNullOrWhiteSpace(expectedLine))
                repairClip.NarrationText = expectedLine;
            state.Input = state.Input with { NarrationMode = "dedicated" };
            state.RestoreOriginalNarration = true;
            state.NarrationReturnPhase = "review-wait";
            repairClip.SpeechDiagnosis = "repaired-adr";
            if (state.ExpectedSpeechLanguage != "en")
            {
                Ask(run, "narration-language", "Dedicated ADR voice replacement currently supports English. Choose English ADR, or keep the video's own speech for another language.",
                    [new("english", "Use English ADR"), new("native", "Keep video-generated speech"), new("cancel", "Stop here")]);
                return "Voice Actor needs your language choice for ADR.";
            }
            var models = await production!.NarrationModelsAsync(ct);
            var adrChoices = new List<AgentChoice>();
            if (models.Contains("voxcpm2")) adrChoices.Add(new("approve-voxcpm", "VoxCPM2 · GPU voice"));
            if (models.Contains("kokoro")) adrChoices.Add(new("approve", "Kokoro · fast local voice"));
            if (models.Contains("eleven_multilingual_v2")) adrChoices.Add(new("approve-cloud", "ElevenLabs · cloud voice (paid)"));
            adrChoices.Add(new("revise", "Revise ADR script"));
            adrChoices.Add(new("cancel", "Stop here"));
            run.Phase = "review-wait";
            Ask(run, "narration-review",
                $"Voice Actor prepared Scene Memory’s dialogue for ADR voice replacement: “{repairClip.NarrationText}”. Your video frames and background sound are kept. The words stay as written. Choose which speech engine speaks them.",
                adrChoices);
            return "Voice Actor prepared Scene Memory’s dialogue for ADR voice approval.";
        }
        if (run.Phase == "narration-plan")
        {
            if (state.ExpectedSpeechLanguage != "en")
            {
                Ask(run, "narration-language", "Dedicated narration currently supports English. Choose English narration, or keep the video's own speech for another language.",
                    [new("english", "Use English narration"), new("native", "Keep video-generated speech"), new("cancel", "Stop here")]);
                return "The narration language needs your choice.";
            }
            // Replacement starts from the approved scene's words, not a fresh paraphrase.
            var originals = state.RestoreOriginalNarration
                ? state.Clips.Select(c => c.NarrationText ?? SceneSpeechTextReview.Expected(c)).ToArray() : null;
            IReadOnlyList<string> scripts = originals != null && originals.Any(s => !string.IsNullOrWhiteSpace(s))
                ? originals : await audio!.NarrationAsync(state.Input.Prompt + "\n" + state.Clarifications, state.Model, state.Clips, ct);
            state.RestoreOriginalNarration = false;
            if (scripts.Count != state.Clips.Count || scripts.All(string.IsNullOrWhiteSpace) || scripts.Any(s => s == null || s.Length > 1500)) throw new InvalidOperationException("Invalid narration script.");
            for (var i = 0; i < scripts.Count; i++)
                if (state.Clips[i].ApprovedAudioVersion == null) state.Clips[i].NarrationText = scripts[i];
            if (state.NarrationReturnPhase != null) {
                // Stay on narration-plan until the question exists. Moving to review-wait
                // first made every retry fail as an unknown phase.
                var models = await production!.NarrationModelsAsync(ct);
                var narrationChoices = new List<AgentChoice>();
                if (models.Contains("voxcpm2")) narrationChoices.Add(new("approve-voxcpm", "VoxCPM2 · GPU voice"));
                if (models.Contains("kokoro")) narrationChoices.Add(new("approve", "Kokoro · fast local voice"));
                if (models.Contains("eleven_multilingual_v2")) narrationChoices.Add(new("approve-cloud", "ElevenLabs · cloud voice (paid)"));
                narrationChoices.Add(new("revise", "Revise narration"));
                narrationChoices.Add(new("cancel", "Stop here"));
                run.Phase = state.NarrationReturnPhase;
                Ask(run, "narration-review", "Review the exact narration for each clip. The words stay as written. Choose which speech engine speaks them. ElevenLabs sends these words to your cloud account. Your video frames are kept.", narrationChoices);
            } else run.Phase = "plan-review";
            return "The narration script is ready. You will approve the exact words before rendering.";
        }
        if (run.Phase == "speech-intent")
        {
            if (state.ExpectedSpeechLanguage == "auto")
            {
                if (!Dedicated(state) && !SceneNativeSpeech.RequestsSpeech(state.Input.Prompt))
                {
                    state.ExpectedSpeechLanguage = "none";
                }
                else
                {
                    state.ExpectedSpeechLanguage = await IdentifySpeechLanguage(state.Input.Prompt, state.Model, ct);
                }
            }
            run.Phase = "plan";
            if (state.ExpectedSpeechLanguage == "unknown")
                Ask(run, "speech-intent", "The story requests speech, but its language is unclear. Choose English, no speech, or enter the intended language and optional dialogue.",
                    [new("english", "English"), new("none", "No speech"), new("correct", "Use the language I enter")]);
            return state.ExpectedSpeechLanguage == "none"
                ? "No spoken dialogue requested in prompt; proceeding without speech."
                : "Dialogue Supervisor checked the intended spoken language.";
        }
        if (run.Phase == "initialize")
        {
            if (stories == null) throw new InvalidOperationException("Story creation is not configured.");
            var story = await stories.EnsureAsync(run.Id, state.StoryName!, ct);
            var created = await ReadMemory(story.WorkspaceId, ct);
            if (created.Connection?.StoryId != story.StoryId || created.Entities.Count != 0 || created.History.Count != 0 || created.Prompts?.Count > 0)
                throw new InvalidOperationException("The new story is not empty or belongs to another connection. No clips were submitted.");
            created = await SeedStarterReferencesAsync(state, created, ct);
            run.WorkspaceId = created.Id;
            state.Input = state.Input with { WorkspaceId = created.Id };
            state.StoryId = story.StoryId; state.StoryName = created.Name;
            state.WorkspaceRevision = ScenePromptReducer.Revision(created);
            run.Phase = state.ProductionEnabled ? "project" : "plan";
            return state.StarterEntityIds.Count > 0
                ? $"Created a new story with {state.StarterEntityIds.Count} tagged reference asset(s) in Scene Memory. Planning your sequence next."
                : "Created a new story with fresh Scene Memory. Planning your sequence next.";
        }
        if (run.Phase == "project")
        {
            if (!state.ReferencesSeeded && state.Input.References is { Count: > 0 })
            {
                var currentWorkspace = await ReadMemory(run.WorkspaceId, ct);
                currentWorkspace = await SeedStarterReferencesAsync(state, currentWorkspace, ct);
                state.WorkspaceRevision = ScenePromptReducer.Revision(currentWorkspace);
            }
            if (state.ResolvingSavedRetake)
            {
                if (!IsDefaultReplacement(state) || await UnchangedAsync(run, state, ct) == null)
                {
                    AskConflict(run);
                    return "The saved replacement changed before it could be resumed.";
                }
                var slot = state.Input.ReplaceClipIndex!.Value;
                var recovered = await production!.RecoverRetakeAsync(run.Id, state.StoryId!, state.StoryName!,
                    state.ProjectId!, slot, state.Input.TotalSeconds, state.FilmClipCount!.Value, ct);
                if (recovered.ProjectId != state.ProjectId || recovered.FilmClipCount != state.FilmClipCount ||
                    recovered.Retake is not { } source || source.Seconds != state.Input.TotalSeconds ||
                    string.IsNullOrWhiteSpace(source.TakeId) || string.IsNullOrWhiteSpace(source.ShotId))
                    throw new SceneRenderInterventionException("Cynelo could not verify this saved take. Reopen the project and choose Replace on the current clip.", "film_changed");
                state.Retake = source;
                state.Input = state.Input with { RetakeId = source.TakeId, ContinuityMedia = "original", ReviewPlan = false };
                state.ResolvingSavedRetake = state.AudioEnabled = state.SpeechReviewEnabled = false;
                state.ReviewWorkspace = null;
                state.PlanProblem = null;
                state.PriorFilmBoundary = null;
                state.NextFilmAnchor = null;
                state.Clips.Clear();
                run.Phase = "plan";
                return $"Recovered clip {slot} from Scene Memory. Keeping the original soundtrack and both cuts.";
            }
            var project = state.Input.RetakeId is { } takeId
                ? await production!.EnsureRetakeAsync(run.Id, state.StoryId!, state.StoryName!, state.Input.ProjectId!,
                    state.Input.ReplaceClipIndex!.Value, takeId, ct)
                : await production!.EnsureProjectAsync(run.Id, state.StoryId!, state.Input.StoryMode!, state.StoryName!, ct,
                    state.Input.ProjectId, state.Input.ReplaceClipIndex, ContinuityMedia(state), state.Input.KeepLaterClips);
            if (state.Input.RetakeId != null)
            {
                if (project.Retake == null || project.Retake.Seconds != state.Input.TotalSeconds)
                    throw new InvalidOperationException("The studio could not confirm the selected take.");
                state.Retake = project.Retake;
            }
            if (state.Input.ProjectId != null && project.ProjectId != state.Input.ProjectId)
                throw new InvalidOperationException("The studio returned a different project for this sequence.");
            if (string.IsNullOrWhiteSpace(project.ProjectId)) throw new InvalidOperationException("Missing project identity.");
            state.ProjectId = project.ProjectId; state.PreviousContinuousMusic = project.ContinuousMusic; state.FilmClipCount = project.FilmClipCount; run.Phase = state.SpeechReviewEnabled ? "speech-intent" : "plan";
            return "Your story’s project is ready. Other projects are unchanged.";
        }
        // Delivery is checkpointed first. Retrying a memory write must never replace a clip twice.
        if (run.Phase == "remember-retake")
        {
            if (state.FinalVideoUrl == null || state.Retake is not { } selected ||
                (state.Clips.SingleOrDefault()?.RetakeInstruction ?? state.Input.RetakeInstruction) is not { } instruction)
                throw new InvalidOperationException("Missing the delivered replacement or its instruction.");
            try
            {
                var saved = await SceneVideoTrace.InvokeAsync("Scene Memory", "memory", "Creator direction", "Save replacement instruction",
                    () => memory.SaveRetakeInstructionAsync(run.WorkspaceId, selected.ShotId, state.WorkspaceRevision, instruction, ct));
                state.WorkspaceRevision = ScenePromptReducer.Revision(saved);
            }
            catch (Exception ex) when (ex is System.Data.DBConcurrencyException or KeyNotFoundException)
            {
                // A concurrent edit wins. The replacement itself has already been delivered.
                run.Status = "completed";
                SceneDirectorRecovery.Record(state, run.Phase, "Keep newer Scene Memory",
                    "The saved shot changed during delivery.", "Replacement delivered without saving its instruction.", SceneVideoRoles.Memory);
                return "Clip replaced. Scene Memory changed during delivery, so your instruction was not saved.";
            }
            run.Status = "completed";
            SceneDirectorRecovery.Record(state, run.Phase, "Remember the creator’s correction",
                "The replacement was accepted and delivered.", "Saved the instruction for this shot only.", SceneVideoRoles.Memory);
            return $"Clip {state.Input.ReplaceClipIndex} replaced. Your instruction is saved in Scene Memory for this shot.";
        }
        if (run.Phase == "finish")
        {
            if (state.Clips.Any(c => !c.Accepted || c.VideoUrl == null)) throw new InvalidOperationException("Unapproved clips cannot be assembled.");
            var keys = state.Clips.Select((c, i) => $"{run.Id}-{i + 1}-{c.RenderAttempt}").ToArray();
            var remember = state.Retake != null && state.Clips.SingleOrDefault()?.RetakeInstruction != null;
            if ((remember || state.VerifiedMixHash != null) && await UnchangedAsync(run, state, ct) == null)
            {
                state.VerifiedMixHash = null;
                return "Scene Memory changed after the shots were checked. Automatic delivery is paused.";
            }
            var result = state.VerifiedMixHash is { } hash
                ? await production!.FinishVerifiedAsync(run.Id, state.ProjectId!, keys, hash, ct,
                    state.Input.ReplaceClipIndex, ContinuityMedia(state), state.Input.KeepLaterClips)
                : state.AudioEnabled
                ? await production!.FinishAudioAsync(run.Id, state.ProjectId!, keys, state.AudioChoice ?? throw new InvalidOperationException("Audio approval is required."), ct,
                    state.Input.ReplaceClipIndex, ContinuityMedia(state), state.Input.KeepLaterClips)
                : await production!.FinishAsync(run.Id, state.ProjectId!, keys, ct,
                    state.Input.ReplaceClipIndex, ContinuityMedia(state), state.Input.KeepLaterClips);
            if (!HttpSceneVideoRenderer.ValidArtifactUrl(result.VideoUrl)) throw new InvalidOperationException("Missing final video.");
            state.FinalVideoUrl = result.VideoUrl;
            SceneDirectorRecovery.Record(state, run.Phase, "Finish the film",
                "All clips were accepted and the studio returned the export.", "Video ready.", "Film editor");
            if (remember)
            {
                run.Phase = "remember-retake";
                return "Replacement delivered. Saving the instruction for this shot.";
            }
            run.Status = "completed";
            return "Your finished video is ready to watch and download.";
        }
        if (run.Phase == "plan-review")
        {
            if (await UnchangedAsync(run, state, ct) == null)
            {
                ClearPlanRecovery(state);
                return "Scene Memory changed.";
            }
            var previewClip = state.Clips[state.ReviewIndex];
            var virtualWorkspace = state.ReviewWorkspace!;
            var scoped = SceneVideoMemoryScope.Select(virtualWorkspace, state, state.ReviewIndex);
            var recovered = state.PlanRecovery;
            var extraction = await InterpretPlanAsync(scoped, previewClip.Prompt, state, ct);
            if (extraction.Questions.Count > 0)
            {
                ClearPlanRecovery(state);
                Ask(run, "planning", string.Join("\n", extraction.Questions).Truncate(4000), [new("explain", "Clarify the plan")]);
                run.Phase = "plan"; return "The plan needs clarification before rendering.";
            }
            CommitReviewedClip(run, state, virtualWorkspace, scoped, previewClip, extraction);
            if (recovered != null)
                SceneDirectorRecovery.Record(state, "plan-review", "Continue the plan",
                    "The interrupted scene check passed.", "Shot validated.", "Planner", state.ReviewIndex - 1);
            return recovered != null ? $"Clip {recovered.ClipNumber} recovered. Scene check complete." :
                "Preparing your plan for review. No video has been submitted.";
        }
        if (run.Phase == "plan")
        {
            if (state.Clips.Count == 0 && IsDefaultReplacement(state))
                return ResolveSavedRetake(run, state);
            var workspace = await UnchangedAsync(run, state, ct);
            if (workspace == null) return "Scene Memory changed.";
            await LoadPriorFilmBoundaryAsync(run, state, workspace, ct);
            if (state.Retake == null) await LoadNextFilmAnchorAsync(run, state, workspace, ct);
            await SyncAndHydrateStage3DTruthAsync(run, state, ct);
            // The approved shot is the plan. A retake must never append another story beat.
            if (state.Retake is { } retake)
            {
                var shot = workspace.Prompts?.SingleOrDefault(p => p.Id == retake.ShotId);
                if (shot == null) { AskConflict(run); return "The saved shot is missing from Scene Memory."; }
                state.ReplacementStageWindow = new(retake.StartFraction, retake.EndFraction);
                state.Clips = [new SceneVideoClip
                {
                    ShotId = shot.Id, Prompt = shot.Prompt, Status = "ready",
                    DurationSeconds = retake.Seconds, NativeSpeechVersion = 1,
                    RetakeInstruction = state.Input.RetakeInstruction ?? shot.RetakeInstruction,
                    VideoPrompt = SceneVideoPromptBuilder.Prepare(workspace, shot.Id, state.WorkspaceRevision).Prompt
                }];
                await LoadNextFilmAnchorAsync(run, state, workspace, ct);
                SceneRetakeComposition.Plan(state, state.Clips[0]);
                state.PlanReviewed = true;
                run.Phase = "submit";
                return state.Clips[0].RetakeInstruction != null
                    ? $"Applying the creator’s correction to clip {state.Input.ReplaceClipIndex} while matching both cuts."
                    : $"Matching clip {state.Input.ReplaceClipIndex} to its neighbors using the approved shot.";
            }
            var durations = new List<int>();
            for (var left = state.Input.TotalSeconds; left > 0; left -= state.Input.ClipSeconds)
                durations.Add(Math.Min(left, state.Input.ClipSeconds));
            state.ReplacementStageWindow = Stage3DVideoChoreographyCompiler.ReplacementWindow(state, workspace, durations.Count);
            // A retained draft was accepted or matched the re-parsed source on retry.
            var plan = state.DialogueReview is { } accepted
                ? new SceneVideoPlan(accepted.Prompts)
                : await planner.PlanAsync(SceneVideoMemoryScope.ForPlanning(workspace, state), state, durations, ct);
            if (!string.IsNullOrWhiteSpace(plan.Question))
            {
                Ask(run, "planning", plan.Question, (plan.Choices ?? []).Select((v, i) => new AgentChoice(i.ToString(), v)).ToArray());
                return "The planner needs your input.";
            }
            if (plan.Clips.Count != durations.Count || plan.Clips.Any(string.IsNullOrWhiteSpace))
                throw new InvalidOperationException("Planner did not return one prompt per clip.");
            var prompts = plan.Clips.Select(p => state.SpeechReviewEnabled && !Dedicated(state)
                ? SceneNativeSpeech.Format(p, state.ExpectedSpeechLanguage) : p).ToArray();
            if (state.SpeechReviewEnabled && !Dedicated(state) &&
                (state.ExpectedSpeechLanguage != "none" || state.DialogueOverride is []) &&
                SceneDialogueReview.Check(state, prompts, durations) is { } issue)
            {
                if (state.DialogueReview is { } review)
                    Ask(run, "dialogue-review", issue, review.Choices(durations, state.ExpectedSpeechLanguage));
                return issue;
            }
            state.DialogueReview = null;
            state.DialogueRepairAttempted = false;
            state.Clips = prompts.Select((p, i) => new SceneVideoClip { ShotId = $"{run.Id}-{i + 1}", Prompt = p,
                DurationSeconds = durations[i], NativeSpeechVersion = 1 }).ToList();
            ClearPlanRecovery(state);
            state.ReviewIndex = 0; state.ReviewWorkspace = state.ProductionEnabled ? workspace : null;
            state.PlannedEntities = [];
            run.Phase = state.ProductionEnabled ? (Dedicated(state) ? "narration-plan" : "plan-review") : "prepare";
            if (!state.ProductionEnabled && state.Input.ReviewPlan && !state.PlanReviewed)
                Ask(run, "review", "The clip plan is ready. Approve it or describe what should change.", [new("approve", "Approve the plan"), new("revise", "Revise the plan")]);
            return $"Planned {state.Clips.Count} consecutive clips covering {state.Input.TotalSeconds} seconds.";
        }
        var clip = state.Clips[state.Current];
        var label = $"Clip {state.Current + 1}/{state.Clips.Count}";
        switch (run.Phase)
        {
            case "director-advice":
                return await RequestDirectorAdviceAsync(run, state, clip, ct);
            case "director-review":
                return await DecideTakeAsync(run, state, clip, label, ct);
            case "ending-recheck":
                return await RecheckEndingAsync(run, state, ct);
            case "design-plan":
            case "motion-plan":
            case "identity-plan":
            case "camera-plan":
            case "performance-plan":
            {
                var phase = run.Phase;
                var brief = SceneFilmQuality.Brief(phase, state, clip);
                clip.CrewBrief[phase] = brief;
                run.Phase = phase switch { "design-plan" => "motion-plan", "motion-plan" => "identity-plan", "identity-plan" => "camera-plan",
                    "camera-plan" => "performance-plan", _ => "submit" };
                return $"{label} · {DescribeStep(phase)}";
            }
            case "restore-take":
            {
                var selected = clip.Takes.Single(t => t.Attempt == clip.PendingTake);
                var key = $"{run.Id}-{state.Current + 1}-{selected.Attempt}";
                if (await UnchangedAsync(run, state, ct) == null) return "Scene Memory changed before selection.";
                if (!await production!.SelectTakeAsync(RenderKey(run, state), key, ct))
                    throw new InvalidOperationException("Could not restore the selected take.");
                clip.PendingTake = null;
                clip.RenderAttempt = selected.Attempt;
                clip.ProviderJobId = selected.JobId;
                clip.VideoUrl = selected.VideoUrl;
                clip.LastFrameUrl = selected.LastFrameUrl;
                clip.VideoPrompt = selected.VideoPrompt;
                clip.ReplacesJobKey = selected.ReplacesJobKey;
                clip.SpeechInstruction = selected.SpeechInstruction;
                clip.RetakeInstruction = selected.RetakeInstruction;
                clip.RetakeFraming = selected.RetakeFraming;
                clip.ProtectForeground = selected.ProtectForeground;
                clip.Boundary = null; clip.Continuity = null; clip.VisualAccepted = false;
                clip.SpeechDiagnosis = null; clip.AudioPreview = null; clip.AudioPreviewReview = null;
                clip.ApprovedAudioVersion = null; clip.AudioDecision = null; clip.KeepOriginalAudio = false;
                clip.Speech = null; clip.SpeechAccepted = false; clip.SpeechVerified = null;
                clip.VisualCues = null; clip.TimelineCues = null; clip.TimelinePrepared = false;
                clip.SpeechRechecks = clip.VisualRechecks = 0;
                clip.EndingRechecked = false;
                clip.TransitionCorrection = null;
                run.Phase = "critic";
                return $"{label} · Restored take {selected.Attempt}. Rechecking its picture and sound.";
            }
            case "color-check":
                SceneFilmQuality.InspectCut(clip, "color");
                run.Phase = "edit-check";
                return $"{label} · Checked lighting and exposure changes.";
            case "edit-check":
                SceneFilmQuality.InspectCut(clip, "editing");
                run.Phase = "audience-check";
                return $"{label} · Checked holds and sudden changes against the edit.";
            case "audience-check":
                SceneFilmQuality.InspectStory(state, clip);
                run.Phase = "take-select";
                return $"{label} · Checked story progression against the preceding shot.";
            case "sound-design":
            case "dialogue-sync":
            {
                int i = clip.Takes.FindIndex(t => t.Attempt == clip.RenderAttempt);
                if (i < 0) return ReviewChecks(run, state, label);
                if (run.Phase == "sound-design") {
                    var note = SceneFilmQuality.SoundDirection(clip);
                    clip.Takes[i] = clip.Takes[i] with { SoundNote = note };
                    if (!Dedicated(state) && state.SpeechReviewEnabled) {
                        run.Phase = "dialogue-sync";
                        return note ?? "No isolated action sound was identified.";
                    }
                } else {
                    var note = SceneFilmQuality.SyncConcern(clip);
                    clip.Takes[i] = clip.Takes[i] with { SyncNote = note };
                    if (note != null) {
                        clip.VisualAccepted = false;
                        clip.RecommendedAttempt = SceneFilmQuality.Recommend(clip.Takes);
                    }
                }
                return ReviewChecks(run, state, label);
            }
            case "take-select":
            {
                SceneFilmQuality.Assess(clip, clip.Scan);
                clip.Scan = null;
                if (state.Input.ReviewTakes == true ||
                    clip.Takes.Count > 1 && !SceneDirectorRecovery.CanSelectCurrent(state, clip))
                    clip.VisualAccepted = false;
                if (state.SpeechReviewEnabled) {
                    run.Phase = "speech-check";
                    return $"{label} · Compared {clip.Takes.Count} take(s). Checking dialogue.";
                }
                if (state.AudioEnabled) { run.Phase = "sound-design"; return "Checking action sounds."; }
                return ReviewChecks(run, state, label);
            }
            case "critic":
            {
                clip.ChecksVersion = 1;
                await SyncAndHydrateStage3DTruthAsync(run, state, ct);
                SceneVideoEvidence? evidence = null;
                try {
                    evidence = state.Input.FilmQuality == true
                        ? (await production!.FilmEvidenceAsync(RenderKey(run, state), clip.VisualRechecks > 0, ct)) with { QualityEnabled = true }
                        : clip.VisualRechecks > 0
                        ? await production!.EvidenceAsync(RenderKey(run, state), true, ct)
                        : await production!.EvidenceAsync(RenderKey(run, state), ct);
                    var previous = state.Current == 0 ? null : await production.EvidenceAsync(
                        $"{run.Id}-{state.Current}-{state.Clips[state.Current - 1].RenderAttempt}", ct);
                    clip.Continuity = await critic!.CheckAsync(SceneBoundaryGuidance.RenderPrompt(state, clip), evidence, previous, ct);
                } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) {
                    log.LogWarning(ex, "Visual inspection unavailable for {RunId}", run.Id);
                    clip.Continuity = new("uncertain", "Automatic visual review was unavailable.", []);
                }
                if (Stage3DVideoChoreographyCompiler.VerifyRenderedCameraAgainst3D(state, state.Current, evidence) is { } stage3DMismatch)
                {
                    var updatedConcerns = (clip.Continuity.Concerns ?? []).ToList();
                    if (!updatedConcerns.Any(c => c.Contains("3D animation camera mismatch", StringComparison.OrdinalIgnoreCase)) && updatedConcerns.Count < 12)
                        updatedConcerns.Add(stage3DMismatch);
                    var mismatchSummary = clip.Continuity.Status == "passed"
                        ? stage3DMismatch
                        : $"{clip.Continuity.Summary} {stage3DMismatch}".Trim();
                    clip.Continuity = clip.Continuity with
                    {
                        Status = "concerns",
                        Summary = mismatchSummary,
                        Concerns = updatedConcerns
                    };
                }
                if (SceneDirectorPolicy.Active(state) && clip.Continuity.Status == "uncertain" && clip.VisualRechecks == 0)
                {
                    clip.VisualRechecks++;
                    SceneDirectorRecovery.Record(state, run.Phase, "Sample different frames",
                        "The first visual check was inconclusive.", "Rechecking the saved take.", "Visual Critic", state.Current);
                    run.DueAt = DateTimeOffset.UtcNow.AddSeconds(3);
                    return "Checking a second set of frames from the saved take.";
                }
                if (evidence?.HasValidEnding() == true && clip.Continuity.Ending is { } ending && ending.Valid()) {
                    // A contradictory frame-difference summary cannot stay "observed". The model is not upgraded the other way.
                    if (evidence.EndingMotion is { Consistent: false }) ending = ending with { Status = "uncertain" };
                    clip.Boundary = new(clip.ShotId, RenderKey(run, state), DateTimeOffset.UtcNow,
                        clip.Continuity.Model ?? "configured-vision-model", evidence.Ending!.Seconds, ending, evidence.DurationSeconds,
                        evidence.OpeningCamera, evidence.EndingCamera);
                    await SaveBoundaryAsync(run.WorkspaceId, clip.Boundary, ct);
                }
                clip.VisualAccepted = clip.Continuity.Status == "passed" && clip.Continuity.Concerns is { Count: 0 };
                if (state.AudioEnabled)
                    await InspectVisualCuesAsync(run, state, clip, ct);
                if (state.Input.FilmQuality == true) {
                    if (evidence is { ExpectedDesigns: > 0 } && (evidence.Designs?.Count ?? 0) != evidence.ExpectedDesigns &&
                        clip.Continuity.Findings is { } findings && findings.GetValueOrDefault("identity")?.Status != "concerns")
                        findings["identity"] = new("uncertain", "A saved design reference could not be verified. Compare the subject manually.");
                    clip.Scan = evidence?.Scan;
                    run.Phase = "color-check";
                    return $"{label} · Visual evidence saved for take selection.";
                }
                if (state.SpeechReviewEnabled) {
                    run.Phase = "speech-check";
                    return "Visual inspection is saved. Checking speech independently before asking for review.";
                }
                return ReviewChecks(run, state, label);
            }
            case "speech-check":
            {
                await InspectSpeech(run, state, ct);
                if (SceneDirectorPolicy.Active(state) && clip.Speech?.Status == "unavailable" && clip.SpeechRechecks == 0)
                {
                    clip.SpeechRechecks++;
                    SceneDirectorRecovery.Record(state, run.Phase, "Repeat the speech check",
                        "Speech inspection was unavailable.", "Reusing the same take.", "Dialogue Supervisor", state.Current);
                    clip.Speech = null;
                    run.DueAt = DateTimeOffset.UtcNow.AddSeconds(3);
                    return "Retrying speech inspection on the same take.";
                }
                if (state.Input.FilmQuality == true && state.AudioEnabled && clip.Takes.Count > 0) {
                    run.Phase = "sound-design"; return "Checking action sounds and speech timing.";
                }
                return ReviewChecks(run, state, label);
            }
            case "prepare":
            {
                var workspace = await UnchangedAsync(run, state, ct);
                if (workspace == null) return "Scene Memory changed.";
                if (state.Current == 0)
                    await LoadPriorFilmBoundaryAsync(run, state, workspace, ct);
                if (state.Current == state.Clips.Count - 1)
                    await LoadNextFilmAnchorAsync(run, state, workspace, ct);
                if (state.ProductionEnabled && state.Current > 0 && !clip.BoundaryBypass &&
                    !await PrepareBoundaryAsync(run, state, ct)) return run.Phase == "ending-recheck"
                        ? "Checking the previous ending again before continuing." : "The previous clip’s ending needs review before continuing.";
                var prompt = clip.Prompt + (string.IsNullOrWhiteSpace(state.Clarifications) ? "" : "\nCreator clarifications: " + state.Clarifications);
                var scoped = SceneVideoMemoryScope.Select(workspace, state);
                var extraction = state.ProductionEnabled && clip.Preview != null ? Rebase(clip.Preview.Extraction, state.PlannedEntities, workspace)
                    : await interpreter.InterpretAsync(scoped, prompt, state.Model, ct);
                if (extraction.Questions.Count > 0)
                {
                    Ask(run, "clarification", string.Join("\n", extraction.Questions).Truncate(4000),
                        [new("preserve", "Preserve the established scene details"), new("explain", "I’ll explain the intended change")]);
                    return $"{label}: Scene Memory needs clarification.";
                }
                var storyClipNumber = (workspace.Prompts?.Count ?? 0) + 1;
                clip.Preview = new(clip.ShotId, state.WorkspaceRevision, prompt, $"Clip {storyClipNumber}", state.Model, extraction,
                    "Video sequence", clip.DurationSeconds);
                clip.BeforePromptsWereNull = workspace.Prompts == null;
                // Validate the retrieval boundary as well as the complete workspace before checkpointing.
                SceneVideoMemoryScope.Validate(workspace, scoped, clip.Preview);
                ScenePromptReducer.Apply(workspace, clip.Preview);
                run.Phase = "commit"; clip.Status = "prepared";
                return $"{label}: checked the action against Scene Memory.";
            }
            case "commit":
            {
                var workspace = await ReadMemory(run.WorkspaceId, ct);
                // A crash after ApplyPrompt is safe: an existing shot proves this exact command was already committed.
                var recorded = workspace.Prompts?.Any(p => p.Id == clip.ShotId) == true;
                if (recorded)
                {
                    var shot = workspace.Prompts!.Single(p => p.Id == clip.ShotId);
                    var introduced = (shot.IntroducedEntityIds ?? []).ToHashSet(StringComparer.Ordinal);
                    var before = workspace with {
                        Entities = workspace.Entities.Where(e => !introduced.Contains(e.Id)).ToArray(),
                        History = workspace.History.Where(f => f.Sequence < shot.FirstSequence).ToArray(),
                        Prompts = clip.BeforePromptsWereNull ? null : workspace.Prompts.Where(p => p.Id != clip.ShotId).ToArray()
                    };
                    if (shot.Prompt != clip.Preview!.Prompt || shot.Label != clip.Preview.Label ||
                        shot.SceneLabel != clip.Preview.SceneLabel || shot.DurationSeconds != clip.Preview.DurationSeconds ||
                        shot.Model != clip.Preview.Model ||
                        JsonSerializer.Serialize(SceneShotDesigns.Capture(workspace.Entities)) != JsonSerializer.Serialize(shot.DesignSnapshots) ||
                        workspace.Prompts.Last().Id != clip.ShotId ||
                        workspace.History.Any(f => f.Sequence > shot.LastSequence) || ScenePromptReducer.Revision(before) != clip.Preview.Revision)
                    { AskConflict(run); return "Scene Memory changed after the interrupted commit."; }
                }
                if (!recorded && ScenePromptReducer.Revision(workspace) != state.WorkspaceRevision)
                { AskConflict(run); return "Scene Memory changed before the shot could be saved."; }
                if (!recorded) workspace = await SceneVideoTrace.InvokeAsync("Scene Memory", "memory", "Recorded facts", "Save approved shot", () => memory.ApplyPromptAsync(run.WorkspaceId, clip.Preview!, ct));
                state.WorkspaceRevision = ScenePromptReducer.Revision(workspace);
                clip.VideoPrompt = SceneVideoPromptBuilder.Prepare(workspace, clip.ShotId, state.WorkspaceRevision).Prompt;
                run.Phase = "submit"; clip.Status = "ready";
                return $"{label}: saved the shot and prepared its continuity-aware render request.";
            }
            case "visual-revise":
            {
                var workspace = await UnchangedAsync(run, state, ct);
                if (workspace == null) return "Scene Memory changed.";
                await SyncAndHydrateStage3DTruthAsync(run, state, ct);
                if (state.Current == 0)
                    await LoadPriorFilmBoundaryAsync(run, state, workspace, ct);
                if (state.Current == state.Clips.Count - 1)
                    await LoadNextFilmAnchorAsync(run, state, workspace, ct);
                var feedback = clip.VisualRevisionContext ?? new SceneVisualRevisionContext(
                    clip.TransitionCorrection ?? "",
                    string.IsNullOrWhiteSpace(clip.TransitionCorrection) ? [] : [clip.TransitionCorrection]);
                var revised = await planner.ReviseVisualPromptAsync(
                    SceneVideoMemoryScope.ForPlanning(workspace, state),
                    state,
                    clip,
                    feedback,
                    ct);
                if (!string.IsNullOrWhiteSpace(revised))
                {
                    var formatted = state.SpeechReviewEnabled && !Dedicated(state)
                        ? SceneNativeSpeech.Format(revised.Trim(), state.ExpectedSpeechLanguage)
                        : revised.Trim();
                    clip.Prompt = formatted;
                    if (workspace.Prompts?.Any(p => p.Id == clip.ShotId) == true)
                    {
                        workspace = await SceneVideoTrace.InvokeAsync(
                            "Scene Memory",
                            "memory",
                            "Updated shot prompt",
                            "Save visually improved shot prompt",
                            () => memory.UpdateShotPromptAsync(run.WorkspaceId, clip.ShotId, state.WorkspaceRevision, clip.Prompt, ct));
                        state.WorkspaceRevision = ScenePromptReducer.Revision(workspace);
                        clip.VideoPrompt = SceneVideoPromptBuilder.Prepare(workspace, clip.ShotId, state.WorkspaceRevision).Prompt;
                    }
                    else
                    {
                        clip.VideoPrompt = clip.Prompt;
                    }
                }
                clip.VisualRevisionContext = null;
                clip.Status = "ready";
                run.Phase = "submit";
                return $"{label}: Planner rewrote the shot prompt using visual review feedback. Starting the improved render.";
            }
            case "reset-render":
            {
                var reset = await renderer.ResetAsync(RenderKey(run, state), ct);
                if (reset.Status is "queued" or "running") return "The original clip is finishing its save. Checking it before starting another attempt.";
                if (reset.Status == "completed") {
                    clip.ProviderJobId = reset.Id;
                    return AcceptJob(run, state, reset, label);
                }
                if (reset.Status != "reset") throw new InvalidOperationException("Cynelo did not acknowledge the clip reset.");
                clip.RenderAttempt++; ResetRender(clip);
                clip.Status = "ready"; clip.VideoUrl = null; clip.LastFrameUrl = null;
                clip.Continuity = null; clip.Speech = null; clip.Accepted = false;
                clip.VisualAccepted = false; clip.SpeechAccepted = false; clip.SpeechVerified = null; clip.AudioDecision = null;
                run.Phase = "submit";
                return $"{label}: the interrupted attempt was retired. Starting this clip again; earlier clips are preserved.";
            }
            case "submit":
            {
                if (!renderer.IsConfigured)
                { Ask(run, "retry", "Cynelo rendering is not connected. Configure its rendering endpoint, then continue.", [new("retry", "Connection ready — continue")]); return "Waiting for Cynelo."; }
                if (clip.PendingAnatomy is { Count: > 0 })
                    return await RememberAnatomyAsync(run, state, clip, ct);
                var renderWorkspace = await UnchangedAsync(run, state, ct);
                if (renderWorkspace == null) return "Scene Memory changed before rendering.";
                if (!clip.AnatomyChecked)
                {
                    await InspectAnatomyAsync(run, state, clip, renderWorkspace, ct);
                    if (clip.PendingAnatomy is { Count: > 0 })
                        return $"{label} · Confirmed character anatomy from visual evidence. Saving to Scene Memory.";
                }
                if (renderWorkspace.Prompts?.FirstOrDefault(p => p.Id == clip.ShotId) is { } renderShot)
                    clip.Performance = ScenePerformance.At(renderWorkspace, renderShot);
                await SyncAndHydrateStage3DTruthAsync(run, state, ct);
                if (state.Input.FilmQuality == true && state.ProductionEnabled && !clip.CrewBrief.ContainsKey("performance-plan")) {
                    run.Phase = "design-plan";
                    return $"{label} · Checking stage, cast, camera and performance before rendering.";
                }
                var job = await renderer.EnsureAsync(RenderKey(run, state), new(run.Id, run.WorkspaceId, clip.ShotId,
                    state.Current + 1, state.Clips.Count, clip.DurationSeconds, SceneNativeSpeech.RenderPrompt(state, clip),
                    state.Current > 0 ? state.Clips[state.Current - 1].LastFrameUrl : null,
                    state.StoryId, state.WorkspaceRevision,
                    state.Current > 0 ? $"{run.Id}-{state.Current}-{state.Clips[state.Current - 1].RenderAttempt}" : null,
                    state.Input.StoryMode ?? (state.Input.WorkspaceId == null ? "new" : "continue"), state.ProjectId, clip.ReplacesJobKey,
                    state.SpeechReviewEnabled ? SpeechDirection(state, clip) : null, SceneBoundaryGuidance.Instruction(state, clip),
                    ContinuityMedia(state), FilmSlot(state), state.Input.KeepLaterClips,
                    state.Retake != null && clip.RetakeFraming?.Conflicts == true ? true : null,
                    clip.ProtectForeground ? true : null), ct);
                clip.SubmittedAt ??= DateTimeOffset.UtcNow; clip.ProviderJobId = job.Id;
                run.Phase = "poll"; clip.Status = "rendering";
                return AcceptJob(run, state, job, label);
            }
            case "poll":
            {
                var prior = string.IsNullOrWhiteSpace(clip.ProviderJobId) ? null : clip.Progress;
                // Reconcile completion before applying a waiting deadline: elapsed time does not imply the job is unfinished.
                var recovering = string.IsNullOrWhiteSpace(clip.ProviderJobId) || state.ServiceDeferrals > 0;
                var job = await CheckJobAsync(run, state, ct);
                if (recovering && job.Status != "failed")
                    SceneDirectorRecovery.Record(state, "poll", "Reconnect to the original render",
                        "The studio confirmed the job for the saved request.",
                        job.Status == "completed" ? "Video recovered for inspection." : "Resumed tracking without a new render.",
                        "Render agent", state.Current);
                if (job.Status == "running" && job.Progress?.Stage is "Processing video" or "Saving video")
                    clip.FinalizingSinceAt ??= DateTimeOffset.UtcNow;
                else
                    clip.FinalizingSinceAt = null;
                var finalizingMinutes = Math.Clamp(options.CurrentValue.FinalizingTimeoutMinutes, 1, 60);
                var finalizingBaseline = clip.FinalizingSinceAt is { } finSince
                    ? (clip.WaitExtendedAt > finSince ? clip.WaitExtendedAt.Value : finSince)
                    : (DateTimeOffset?)null;
                if (job.Status == "running" && finalizingBaseline != null && DateTimeOffset.UtcNow - finalizingBaseline.Value > TimeSpan.FromMinutes(finalizingMinutes))
                {
                    if (SceneDirectorProgress.TryExtend(state, job, prior, DateTimeOffset.UtcNow))
                        return ContinueProgressingJob(run, state, job, label);
                    Ask(run, "timeout", $"{label}: The renderer finished, but Cynelo has been saving and preparing this clip for over {finalizingMinutes} minutes. Keep waiting for the same job or start this clip over?", [new("wait", "Keep waiting"), new("restart", "Start this clip over · keep completed clips")]);
                    ScheduleObservation(run);
                    SceneDirectorRecovery.Record(state, run.Phase, "Hold the current render",
                        "Saving the clip exceeded its time limit.", "Monitoring while you decide.", "Render agent", state.Current);
                    return "Clip finalization time limit reached.";
                }
                // Give the GPU its full time once it takes the job. A confirmed queue wait
                // has its own bounded deadline and must not consume the render allowance.
                var deadlineFrom = clip.WaitExtendedAt ?? clip.SubmittedAt;
                if (job.Status == "running" && clip.LastQueuedAt > deadlineFrom)
                    deadlineFrom = clip.LastQueuedAt;
                if (job.Status is "queued" or "running" && DateTimeOffset.UtcNow - deadlineFrom
                    > TimeSpan.FromMinutes(Math.Clamp(options.CurrentValue.RenderTimeoutMinutes, 1, 240)))
                {
                    if (job.Status == "queued")
                    {
                        Ask(run, "timeout", $"{label} is still in the renderer’s queue. We’ll continue automatically when it starts.",
                            [new("wait", "Keep waiting")], "renderer_queued");
                        ScheduleObservation(run);
                        return "Still monitoring the queued clip. No new render was submitted.";
                    }
                    if (SceneDirectorProgress.TryExtend(state, job, prior, DateTimeOffset.UtcNow))
                        return ContinueProgressingJob(run, state, job, label);
                    Ask(run, "timeout", $"{label}: Cynelo is taking longer than expected. Keep waiting for the same job? Status checks continue while you decide.", [new("wait", "Keep waiting"), new("restart", "Start this clip over · keep completed clips")]);
                    ScheduleObservation(run);
                    SceneDirectorRecovery.Record(state, run.Phase, "Hold the current render",
                        "The job reached its deadline without enough new progress for another extension.",
                        "Monitoring while you decide.", "Render agent", state.Current);
                    return "Render time limit reached.";
                }
                return AcceptJob(run, state, job, label);
            }
            default: throw new InvalidOperationException("Unknown scene-video phase.");
        }
    }
    /// <summary>
    /// Detects tight non-poll phase loops (same phase repeating 6+ times or 2–3 phases oscillating
    /// without advancing the active clip or review index) so the workflow pauses safely instead of spinning.
    /// </summary>
    public static bool DetectPhaseLoop(SceneVideoState state, string phase)
    {
        var key = $"{phase}:{state.Current}:{state.ReviewIndex}";
        if (phase == "plan-review" && state.PlanCheckpoint != null)
            key += $":{ScenePlanDeadline.Position(state.PlanCheckpoint)}";
        state.RecentPhaseKeys.Add(key);
        if (state.RecentPhaseKeys.Count > 12)
            state.RecentPhaseKeys.RemoveRange(0, state.RecentPhaseKeys.Count - 12);

        var count = state.RecentPhaseKeys.Count;
        // 1. Same exact (phase, clip, reviewIndex) 6 times in a row
        if (count >= 6 && state.RecentPhaseKeys.Skip(count - 6).All(k => k == key))
            return true;

        // 2. 2-phase oscillation (e.g. A,B,A,B,A,B,A,B) without advancing clip/review
        if (count >= 8)
        {
            var last8 = state.RecentPhaseKeys.Skip(count - 8).ToArray();
            if (last8.Distinct().Count() <= 2 && last8.Count(k => k == key) >= 4)
                return true;
        }

        // 3. 3-phase oscillation (e.g. A,B,C,A,B,C,A,B,C) without advancing clip/review
        if (count >= 9)
        {
            var last9 = state.RecentPhaseKeys.Skip(count - 9).ToArray();
            var groups = last9.GroupBy(k => k).ToArray();
            if (groups.Length <= 3 && groups.All(g => g.Count() >= 3))
                return true;
        }

        return false;
    }

    private void ScheduleObservation(AgentRun run, int consecutiveFailures = 0)
    {
        var baseSeconds = Math.Clamp(options.CurrentValue.WaitingPollSeconds, 5, 300);
        var delaySeconds = consecutiveFailures <= 0
            ? baseSeconds
            : Math.Min(300, baseSeconds * (1 << Math.Min(4, consecutiveFailures)));
        run.DueAt = DateTimeOffset.UtcNow.AddSeconds(delaySeconds);
    }

    private async Task<SceneRenderJob> CheckJobAsync(AgentRun run, SceneVideoState state, CancellationToken ct)
    {
        var clip = state.Clips[state.Current];
        // A run saved before queue timing was tracked may already have waited for a GPU.
        if (clip.LastQueuedAt == null && clip.LastCheckSucceeded == true &&
            clip.RendererStatus == "queued" && clip.Progress?.Stage == "Queued")
            clip.LastQueuedAt = clip.LastCheckedAt;
        clip.LastCheckedAt = DateTimeOffset.UtcNow;
        clip.LastCheckSucceeded = false;
        var job = await renderer.GetAsync(RenderKey(run, state), ct);
        // A lost submit response can leave the provider ID empty even though the stable request key exists.
        if (clip.ProviderJobId != null && job.Id != clip.ProviderJobId)
            throw new SceneRenderInterventionException("The saved attempt no longer matches the connected render. Reconnect to the original studio or start this clip over.", "job_identity_changed");
        clip.ProviderJobId ??= job.Id;
        if (job.Status is not ("queued" or "running" or "completed" or "failed")) throw new InvalidOperationException("Invalid render status.");
        if (job.Status == "completed" && (!HttpSceneVideoRenderer.ValidArtifactUrl(job.VideoUrl)
            || (state.Current < state.Clips.Count - 1 && !HttpSceneVideoRenderer.ValidArtifactUrl(job.LastFrameUrl))))
            throw new InvalidOperationException("Completed render is missing a video or continuation frame.");
        if (job.Status == "queued") clip.LastQueuedAt = clip.LastCheckedAt;
        clip.LastCheckSucceeded = true; clip.RendererStatus = job.Status;
        clip.Progress = NormalizeProgress(job);
        if (job.References != null) clip.References = job.References;
        return job;
    }

    private async Task ObserveWaitingAsync(AgentRunLease lease, SceneVideoState state, CancellationToken ct)
    {
        var run = lease.Run;
        if (run.Phase == "plan-review" && run.Question?.Kind == "retry") {
            Ask(run, "planning-retry", $"Clip {ClipFilmSlot(state, state.ReviewIndex) ?? state.ReviewIndex + 1} could not finish its scene check. Earlier checked shots and narration are preserved. Resume the failed check, start this shot’s planning over, or revise its instructions.", PlanningChoicesFor(run, state.PlanProblem));
            await runs.SaveAsync(lease, "Planner", "waiting", run.Question!.Prompt, ct);
            return;
        }
        if (!WaitMonitors.Any(m => m.Workflow == run.Workflow && m.Phase == run.Phase && m.QuestionKind == run.Question?.Kind))
            throw new InvalidOperationException("This human decision cannot be monitored automatically.");
        var clip = state.Clips[state.Current];
        var label = $"Clip {state.Current + 1}/{state.Clips.Count}";
        var observer = run.Question?.Kind == "continuity" ? SceneVideoRoles.DialogueSupervisor : "Render agent";
        var observedPhase = run.Phase; var exchangeId = Guid.NewGuid().ToString("N");
        await runs.ActivityAsync(lease, "Director", "Refresh the existing job or inspection while waiting.", ct, new("Director", observer, observedPhase, exchangeId));
        if (run.Question?.Kind == "continuity") {
            run.Phase = "review-wait"; // One observation for old checkpoints, never a recurring review poll.
            if (state.SpeechReviewEnabled && clip.Speech == null) {
                await InspectSpeech(run, state, ct);
                run.State = JsonSerializer.SerializeToElement(state);
                await runs.SaveAsync(lease, SceneVideoRoles.DialogueSupervisor, "observation", "Visual approval is still pending. " + clip.Speech!.Summary, ct, new(observer, "Director", observedPhase, exchangeId));
            } else {
                ScheduleObservation(run);
                await runs.SaveAsync(lease, SceneVideoRoles.DialogueSupervisor, "observation", run.Summary, ct, new(observer, "Director", observedPhase, exchangeId));
            }
            return;
        }
        string summary;
        try
        {
            var job = await CheckJobAsync(run, state, ct);
            state.WaitingObserveFailures = 0;
            if (job.Status == "completed")
            {
                run.Question = null;
                if (state.ProductionEnabled) run.Status = "running";
                SceneDirectorRecovery.Record(state, observedPhase, "Resume the saved job",
                    "The render finished while waiting.", "Video recovered for inspection.", "Render agent", state.Current);
                summary = AcceptJob(run, state, job, label);
                if (!run.IsTerminal && !state.ProductionEnabled)
                {
                    summary = $"{label} finished while waiting for your input. The video is ready. Continue with the next clip?";
                    Ask(run, "continue", summary, [new("continue", "Continue with the next clip"), new("cancel", "Stop here")]);
                }
            }
            else if (job.Status == "failed")
            {
                clip.Status = "failed";
                summary = $"{label}: Cynelo reported a failed render while waiting. Start a new attempt?";
                Ask(run, "render-failed", summary, [new("retry", "Render this clip again"), new("cancel", "Stop here")]);
            }
            else if (job.Status == "running" && run.Question is { Kind: "timeout", Code: "renderer_queued" } &&
                job.Progress?.Stage is "Preparing video" or "Generating video" or "Processing video" or "Saving video")
            {
                run.Status = "running"; run.Question = null; run.Failures = 0;
                summary = AcceptJob(run, state, job, label);
                SceneDirectorRecovery.Record(state, observedPhase, "Resume the queued clip",
                    "The renderer started the original job.", "Tracking the same render.", SceneVideoRoles.Render, state.Current);
            }
            else if (job.Status is "running" or "queued" && run.Question?.Kind == "retry")
            {
                // The operational problem is resolved by evidence from the existing job.
                // This does not approve a plan, create another attempt, or bypass a timeout decision.
                run.Status = "running"; run.Question = null; run.Failures = 0;
                clip.WaitExtendedAt = DateTimeOffset.UtcNow;
                SceneDirectorRecovery.Record(state, observedPhase, "Resume the saved job",
                    "The studio confirmed the original render is active.", "Tracking resumed without resubmitting.", "Render agent", state.Current);
                summary = $"{label}: Tracking recovered. Continuing the existing Cynelo job; no duplicate render was submitted.{ProgressSummary(clip)}";
            }
            else if (job.Status is "running" or "queued")
                summary = $"{label}: Cynelo is still {job.Status}.{ProgressSummary(clip)} Checking automatically while waiting for your input; no new clips will start.";
            else throw new InvalidOperationException("Invalid render status.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            state.WaitingObserveFailures++;
            log.LogWarning(ex, "Could not observe rendering for waiting run {RunId} (consecutive failures={Failures})", run.Id, state.WaitingObserveFailures);
            var choices = RecoveryChoices(run, state);
            var code = ex is SceneRenderInterventionException interventionEx ? interventionEx.Code : null;
            var prompt = ex is SceneRenderInterventionException intervention ? intervention.Message
                : $"{label}: The existing render could not be reached. Reconnect and retry, or start this clip over. Completed clips are preserved.";
            if (run.Question?.Kind == "retry" && (run.Question.Prompt != prompt || run.Question.Code != code || !run.Question.Choices.SequenceEqual(choices)))
                Ask(run, "retry", prompt, choices, code);
            summary = ex is SceneRenderInterventionException
                ? $"{label}: {ex.Message} Status checks continue; no new render was submitted."
                : $"{label}: Could not refresh Cynelo's status. The last known result is preserved. Status checks will retry automatically; no new render was submitted.";
        }
        ScheduleObservation(run, state.WaitingObserveFailures);
        run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "Render agent", "observation", summary, ct, new(observer, "Director", observedPhase, exchangeId));
    }

    private string AcceptJob(AgentRun run, SceneVideoState state, SceneRenderJob job, string label)
    {
        var clip = state.Clips[state.Current];
        clip.RendererStatus = job.Status; clip.LastCheckedAt = DateTimeOffset.UtcNow; clip.LastCheckSucceeded = true;
        clip.Progress = NormalizeProgress(job);
        if (job.References != null) clip.References = job.References;
        if (job.Status == "failed")
        {
            if (clip.RenderAttempt >= state.MaxAttempts || clip.DirectorRetakeAttempt == clip.RenderAttempt)
            {
                SceneDirectorRecovery.Record(state, run.Phase, "Pause after a failed render",
                    "The studio confirmed a failure and the automatic attempt limit was reached.",
                    "A new attempt needs your approval.", "Render agent", state.Current);
                Ask(run, "render-failed", $"{label}: Cynelo reported a failed render after {clip.RenderAttempt} attempts. Start a new attempt?", [new("retry", "Render this clip again")]);
            }
            else
            {
                clip.RenderAttempt++; ResetRender(clip); run.Phase = "submit";
                SceneDirectorRecovery.Record(state, "poll", "Retry a failed render",
                    "The studio confirmed a terminal failure.", $"Scheduled attempt {clip.RenderAttempt} of {state.MaxAttempts}.",
                    "Render agent", state.Current);
            }
            return $"{label}: Cynelo reported a failed render.";
        }
        if (job.Status != "completed")
        {
            if (job.Status is not ("queued" or "running")) throw new InvalidOperationException("Invalid render status.");
            run.DueAt = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(options.CurrentValue.PollSeconds, 1, 60));
            var selection = clip.References is { } refs
                ? $" Using {refs.Selected} of {refs.Available} reference images across {refs.Designs} designs." : "";
            return $"{label}: Cynelo is {job.Status}.{ProgressSummary(clip)}{selection} {state.Current} clips are ready.";
        }
        if (!HttpSceneVideoRenderer.ValidArtifactUrl(job.VideoUrl) ||
            (state.Current < state.Clips.Count - 1 && !HttpSceneVideoRenderer.ValidArtifactUrl(job.LastFrameUrl)))
            throw new InvalidOperationException("Completed render is missing a video or continuation frame.");
        clip.VideoUrl = job.VideoUrl; clip.LastFrameUrl = job.LastFrameUrl; clip.Status = "completed";
        if (state.ProductionEnabled) { run.Phase = "critic"; return $"{label} is saved. Checking visual continuity."; }
        return AdvanceClip(run, state, label);
    }
    private async Task<string> IdentifySpeechLanguage(string prompt, string model, CancellationToken ct)
    {
        // Speech-language assist belongs to the Dialogue Supervisor (LLM), not the Director mailbox.
        try
        {
            using (SceneVideoTrace.SwitchRole(SceneVideoRoles.DialogueSupervisor))
                return await audio!.SpeechLanguageAsync(prompt, model, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException or KeyNotFoundException) { return "unknown"; }
    }
    private async Task AskBackground(AgentRun run, SceneVideoState state, string returnPhase, CancellationToken ct)
    {
        state.BackgroundReturnPhase = returnPhase;
        // Availability is an Audio Engineer tool assist — never attribute it to the Director.
        bool available;
        using (SceneVideoTrace.SwitchRole(SceneVideoRoles.AudioEngineer))
            available = await production!.MatchingMusicAvailableAsync(ct);
        var choices = new List<AgentChoice> { new("preserve", "Preserve original background music") };
        choices.Add(new("matching", available ? "Recreate a closely matching instrumental" : "Recreate matching instrumental · setup needed", available ? null : true));
        choices.Add(new("matching-clean", "Cleaner recreation · allow more variation", available ? null : true));
        choices.Add(new("cancel", "Stop here"));
        Ask(run, "narration-background", "Choose the background under your approved narration. Preserve keeps the original music as closely as voice removal allows. Recreate uses the actual background as an audio reference to retain its melody, rhythm, instruments and progression; you will compare the result before approval." +
            (available ? "" : " Matching music needs the reference-audio music service to be configured first."), choices);
    }

    private sealed record MixReply(double SpeechDb, double MusicDb, bool ContinuousMusic);

    private static bool Dedicated(SceneVideoState state) => state.Input.NarrationMode == "dedicated";
    private async Task InspectSpeech(AgentRun run, SceneVideoState state, CancellationToken ct)
    {
        var clip = state.Clips[state.Current];
        SceneWorkspace? workspace = null;
        if (!string.IsNullOrWhiteSpace(run.WorkspaceId))
        {
            try { workspace = await ReadMemory(run.WorkspaceId, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { log.LogWarning(ex, "Could not read Scene Memory for expected speech on {RunId}", run.Id); }
        }
        var expectedFromMemory = SceneSpeechTextReview.Expected(clip, workspace);
        clip.ExpectedSpeechText = Dedicated(state) ? clip.NarrationText : expectedFromMemory;
        if (clip.Speech != null) return; // Persisted evidence is reused after actor restarts and human decisions.
        try {
            clip.Speech = SceneSpeechTiming.Normalize(await production!.InspectSpeechAsync(RenderKey(run, state), ct));
            var heard = clip.Speech;
            var matches = heard.Status == "detected" && heard.Confidence >= .85 && heard.Language == state.ExpectedSpeechLanguage;
            var expectedWords = Dedicated(state) ? "" : expectedFromMemory;
            SceneSpeechTextReview? review = null;
            if (!string.IsNullOrWhiteSpace(heard.Transcript)) {
                var reviewContext = JsonSerializer.Serialize(new {
                    scene = clip.Prompt,
                    correction = clip.SpeechInstruction,
                    expectedSpeech = expectedWords,
                    expectedLanguage = state.ExpectedSpeechLanguage
                });
                review = await SceneSpeechTextReview.Evaluate(audio!, reviewContext,
                    expectedWords, state.Model, heard, ct, state.ExpectedSpeechLanguage);
                clip.Speech = SceneSpeechTiming.Normalize(heard with { Issues = review.Issues });
                if (expectedWords.Length > 0 && !SceneNativeSpeech.Matches(expectedWords, heard.Transcript)) {
                    matches = false;
                    clip.Speech = SceneSpeechTiming.Normalize(clip.Speech with { Status = "uncertain", Summary = "Dialogue Supervisor found that the recognized words do not match Scene Memory’s expected dialogue. Listen to the clip and choose ADR repair, keep, or regenerate." });
                } else if (review.Status != "passed") {
                    if (matches) clip.Speech = SceneSpeechTiming.Normalize(clip.Speech with { Status = "uncertain", Summary = "The detected language matches, but Dialogue Supervisor could not confidently understand or verify the words against Scene Memory." });
                    matches = false;
                }
            }
            if (string.IsNullOrWhiteSpace(heard.Transcript)) matches = false;
            clip.SpeechVerified = !Dedicated(state) && (matches || (heard.Status == "no-speech" && state.ExpectedSpeechLanguage == "none"));
            clip.SpeechAccepted = clip.SpeechVerified == true;
            clip.SpeechDiagnosis = clip.SpeechVerified == true
                ? "matched"
                : SceneSpeechTextReview.ClassifyDiagnosis(expectedWords, state.ExpectedSpeechLanguage, clip.Speech, review);
            if (!Dedicated(state) && clip.SpeechDiagnosis == "hallucinated-speech") {
                clip.Speech = SceneSpeechTiming.Normalize(clip.Speech with {
                    Status = "uncertain",
                    Summary = "Dialogue Supervisor detected unintended speech where Scene Memory expects none. You can remove the hallucinated vocals while keeping the video and background sound."
                });
            }
            // Only commit verified speech timing to Scene Memory — never pollute Scene Memory with flagged gibberish.
            if (clip.SpeechVerified == true || Dedicated(state))
                await SaveSpeechMomentAsync(run, state, clip, ct);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) {
            log.LogWarning(ex, "Speech inspection unavailable for {RunId}", run.Id);
            clip.Speech = SceneSpeechTiming.Normalize(new("unavailable", null, 0, "", "Speech inspection was unavailable. Listen before deciding."));
            clip.SpeechVerified = false; clip.SpeechAccepted = false; clip.SpeechDiagnosis = "uncertain"; // Planned replacement is not verified audio.
        }
    }
    private static string ReviewChecks(AgentRun run, SceneVideoState state, string label)
    {
        var clip = state.Clips[state.Current];
        if (run.Reply == null && (SceneDirectorRecovery.CanDirect(state) ||
            run.Phase == "take-select" && SceneDirectorRecovery.Options(state, clip).Contains("protect-ending")) &&
            run.Phase is "critic" or "take-select" or "speech-check" or "sound-design" or "dialogue-sync")
        {
            run.Phase = "director-review";
            return "Crew checks saved. The Director will review this take.";
        }
        if (!clip.VisualAccepted) {
            run.Phase = "review-wait";
            Ask(run, "continuity", (clip.Continuity?.Summary ?? "Visual review needs your attention.") + " Review the saved clip. " +
                (Dedicated(state) ? "Its speech will be replaced with your approved narration." : clip.Speech?.Summary ?? ""),
                VisualChoices(state, clip));
            return "Both checks are saved; visual approval is needed.";
        }
        if (state.SpeechReviewEnabled && clip.Speech == null) { run.Phase = "speech-check"; return "Checking speech and language."; }
        if (Dedicated(state) && state.SpeechReviewEnabled) {
            clip.SpeechAccepted = false; // Also correct old checkpoints that treated deferred narration as a pass.
            if (state.AudioEnabled && state.ProductionEnabled) return AdvanceClip(run, state, label);
            if (!clip.AudioReviewRequired || clip.AudioDecision == "replace-with-narration") return AdvanceClip(run, state, label);
            var dedicated = new List<AgentChoice> {
                new("replace", "Replace speech with approved narration"), new("narration", "Review or revise the narration"),
                new("recheck", "Recheck original speech") };
            if (SceneSpeechTiming.OfferSkip(clip.Speech)) dedicated.Add(new("skip-timing", "Continue without word timing"));
            dedicated.Add(new("cancel", "Stop here"));
            Ask(run, "speech-review", $"{label}: Visuals are approved. You are hearing the original H3 audio. Separate narration is planned, but it has not been generated or verified yet. Confirm replacement to continue, review the narration script, or recheck the original speech. You will review the final narration before delivery.",
                dedicated);
            return "Visuals approved. Waiting for your audio decision; the next clip has not started.";
        }
        if (!state.SpeechReviewEnabled || (clip.SpeechAccepted && (!clip.AudioReviewRequired || HasApprovedNativeAudioDecision(clip)))) return AdvanceClip(run, state, label);
        var choices = new List<AgentChoice>();
        if (state.AudioEnabled && clip.SpeechDiagnosis == "hallucinated-speech")
            choices.Add(new("strip-vocals", "Remove hallucinated speech · keep video & sound bed"));
        if (state.AudioEnabled && clip.SpeechDiagnosis == "mismatched-dialogue" && !string.IsNullOrWhiteSpace(clip.ExpectedSpeechText))
            choices.Add(new("adr-repair", "Replace with Scene Memory dialogue · keep video"));
        choices.Add(new("accept", "Approve this audio"));
        choices.Add(new("recheck", "Check speech again · no new render"));
        // Untimed/unavailable clocks are durable until skip or a successful timing pass — do not only offer Retry.
        if (SceneSpeechTiming.OfferSkip(clip.Speech))
            choices.Add(new("skip-timing", "Continue without word timing"));
        var noSpeechExpected = state.ExpectedSpeechLanguage == "none" && string.IsNullOrWhiteSpace(clip.ExpectedSpeechText);
        if (clip.SpeechRetries < 2) {
            if (!noSpeechExpected)
                choices.Add(new("english", "Regenerate with English speech"));
            choices.Add(new("none", "Regenerate without speech"));
            if (!noSpeechExpected)
                choices.Add(new("correct", "Regenerate with my language / dialogue"));
        }
        if (state.AudioEnabled && !noSpeechExpected) choices.Add(new("narration", "Replace with narration · keep video"));
        choices.Add(new("cancel", "Stop here"));
        var timingNote = SceneSpeechTiming.OfferSkip(clip.Speech)
            ? " Word timing is unavailable; you can continue without it, or check speech again."
            : "";
        var expectedNote = !string.IsNullOrWhiteSpace(clip.ExpectedSpeechText)
            ? $" Expected dialogue (Scene Memory): “{clip.ExpectedSpeechText}”."
            : "";
        var promptText = noSpeechExpected
            ? $"{label}: Visuals are approved. {clip.Speech!.Summary} No speech was requested for this clip. Listen before deciding.{timingNote} You can remove any unintended vocals while keeping the video, approve as-is, or regenerate without speech."
            : $"{label}: Visuals are approved. {clip.Speech!.Summary} Expected: {LanguageName(state.ExpectedSpeechLanguage)}.{expectedNote} Listen before deciding.{timingNote} Regenerating creates a new video take and may change its visuals. Enter a language and optional exact dialogue for a correction.";
        Ask(run, "speech-review", promptText, choices);
        return "Speech needs your decision.";
    }
    private static IReadOnlyList<AgentChoice> VisualChoices(SceneVideoState state, SceneVideoClip clip)
    {
        var choices = new List<AgentChoice> {
            new("accept", state.SpeechReviewEnabled ? "Keep visuals · review audio next" : "Keep these visuals") };
        if (state.SpeechReviewEnabled || state.AudioEnabled)
            choices.Add(new("accept-skip-audio", "Keep visuals · skip audio"));
        if (state.Input.FilmQuality == true && state.ProjectId != null)
            foreach (var take in clip.Takes.Where(t => t.Attempt != clip.RenderAttempt && !string.IsNullOrWhiteSpace(t.JobId)))
                choices.Add(new($"use-take-{take.Attempt}", $"Restore take {take.Attempt} · no new render"));
        if (clip.VisualRetries < 2 && state.Retake == null)
            choices.Add(new("improve-visuals", "Improve visuals using this review · regenerate clip"));
        choices.Add(new("recheck", "Check the transition again · no new render"));
        if (clip.VisualRetries < 2) choices.Add(new("regenerate", "Regenerate this clip · keep earlier clips"));
        choices.Add(new("cancel", "Stop here")); return choices;
    }
    private async Task LoadPriorFilmBoundaryAsync(AgentRun run, SceneVideoState state, SceneWorkspace workspace, CancellationToken ct)
    {
        if (state.PriorFilmBoundary != null) return;
        if (!string.Equals(state.Input?.StoryMode, "continue", StringComparison.OrdinalIgnoreCase)) return;
        if (state.Input?.ReplaceClipIndex == 1) return;
        var prompts = workspace.Prompts;
        if (prompts == null || prompts.Count == 0) return;
        var prevIndex = state.Input?.ReplaceClipIndex is { } slot && slot > 1
            ? Math.Min(slot - 2, prompts.Count - 1)
            : prompts.Count - 1;
        if (prevIndex < 0) return;
        var prevShot = state.Retake is { } retake
            ? prompts.FirstOrDefault(p => p.Id == retake.PreviousShotId)
            : prompts[prevIndex];
        if (prevShot == null) return;
        try
        {
            var boundaries = await memory.ReadBoundariesAsync(run.WorkspaceId, prevShot.Id, state.Retake?.PreviousKey, ct);
            var observed = boundaries
                .Where(b => b.Ending is { Status: "observed" } e && e.Valid())
                .OrderByDescending(b => b.ObservedAt)
                .FirstOrDefault();
            if (observed != null)
                state.PriorFilmBoundary = observed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Could not load prior film boundary for continuation run {RunId}", run.Id);
        }
    }

    private async Task LoadNextFilmAnchorAsync(AgentRun run, SceneVideoState state, SceneWorkspace workspace, CancellationToken ct)
    {
        if (state.NextFilmAnchor != null) return;
        if (!string.Equals(state.Input?.StoryMode, "continue", StringComparison.OrdinalIgnoreCase)) return;
        if (state.Input?.KeepLaterClips != true || state.Input.ReplaceClipIndex is not { } replaceSlot || replaceSlot < 1) return;
        var replacementCount = state.Clips.Count > 0
            ? state.Clips.Count
            : Math.Max(1, (int)Math.Ceiling((double)state.Input.TotalSeconds / Math.Max(1, state.Input.ClipSeconds)));
        var nextSlot = replaceSlot + replacementCount;
        if (state.FilmClipCount is { } totalClips && nextSlot > totalClips) return;

        SceneAnchorEvidence? anchorEvidence = null;
        if (state.ProductionEnabled && production != null && !string.IsNullOrWhiteSpace(state.ProjectId))
        {
            try
            {
                using (SceneVideoTrace.SwitchRole(SceneVideoRoles.VisualCritic))
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    if (state.Retake != null) budget.CancelAfter(TimeSpan.FromSeconds(5));
                    anchorEvidence = await production.AnchorEvidenceAsync(run.Id, state.ProjectId!, nextSlot,
                        ContinuityMedia(state), budget.Token).WaitAsync(budget.Token);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not load next-clip anchor evidence for slot {Slot} on run {RunId}", nextSlot, run.Id);
            }
        }

        var prompts = workspace.Prompts ?? [];
        var nextShot = state.Retake is { } retake
            ? prompts.FirstOrDefault(p => p.Id == retake.NextShotId)
            : nextSlot - 1 >= 0 && nextSlot - 1 < prompts.Count ? prompts[nextSlot - 1] : null;
        if (anchorEvidence == null && nextShot == null &&
            !(state.Retake != null && state.FilmClipCount >= nextSlot)) return;

        var anchorPrompt = !string.IsNullOrWhiteSpace(anchorEvidence?.Prompt)
            ? anchorEvidence!.Prompt!.Trim()
            : nextShot?.Prompt?.Trim();

        SceneBoundaryState? observedOpening = null;
        // Check the actual conditioning image, not the next shot's planned story.
        // Decide before submission so retries of the same render key use identical inputs.
        if (state.Retake != null && state.Clips.SingleOrDefault() is { RetakeInstruction: { Length: > 0 } note } target)
        {
            if (anchorEvidence?.Opening?.Valid() == true && critic != null)
            {
                try
                {
                    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    budget.CancelAfter(TimeSpan.FromSeconds(30));
                    using (SceneVideoTrace.SwitchRole(SceneVideoRoles.VisualCritic))
                        target.RetakeFraming = await critic.CheckRetakeFramingAsync(note, anchorEvidence.Opening, budget.Token).WaitAsync(budget.Token);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "Could not check retake framing for slot {Slot}.", nextSlot);
                }
            }
            var unverified = target.RetakeFraming == null;
            if (unverified && SceneBoundaryGuidance.RequiresVisibleEnding(note))
                target.RetakeFraming = new(true, SceneBoundaryGuidance.ProtectEnding);
            if (target.RetakeFraming?.Conflicts == true)
            {
                SceneDirectorRecovery.Record(state, "retake-framing", "Prioritize the creator’s correction",
                    unverified ? $"Could not verify that clip {nextSlot} opens with the requested subject still visible."
                        : $"Forcing the opening frame of clip {nextSlot} would conflict with the correction.",
                    "Match camera movement and lighting without forcing the final pose.",
                    unverified ? SceneVideoRoles.Director : SceneVideoRoles.VisualCritic, state.Current);
            }
        }
        if (state.Retake == null && anchorEvidence?.Opening?.Valid() == true && critic != null)
        {
            try
            {
                using (SceneVideoTrace.SwitchRole(SceneVideoRoles.VisualCritic))
                    observedOpening = await critic.InspectOpeningAsync(anchorPrompt, anchorEvidence.Opening, anchorEvidence.OpeningCamera, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Could not inspect opening state of anchor clip {Slot} on run {RunId}", nextSlot, run.Id);
            }
        }

        state.NextFilmAnchor = new SceneFilmAnchor(
            FilmSlot: nextSlot,
            ShotId: nextShot?.Id,
            Prompt: anchorPrompt,
            DurationSeconds: anchorEvidence?.DurationSeconds ?? nextShot?.DurationSeconds,
            ObservedState: observedOpening,
            Camera: anchorEvidence?.OpeningCamera);
    }

    private async Task<bool> PrepareBoundaryAsync(AgentRun run, SceneVideoState state, CancellationToken ct)
    {
        var prior = state.Clips[state.Current - 1];
        var key = $"{run.Id}-{state.Current}-{prior.RenderAttempt}";
        if (prior.Boundary?.RenderKey != key || prior.Boundary.ShotId != prior.ShotId) prior.Boundary = null;
        prior.Boundary ??= (await memory.ReadBoundariesAsync(run.WorkspaceId, prior.ShotId, key, ct))
            .FirstOrDefault(b => b.ShotId == prior.ShotId && b.RenderKey == key);
        if (prior.Boundary?.Ending is { Status: "observed" } observed && observed.Valid()) return true;

        // The picture was already reviewed. Even with plan review on or Director Mode off,
        // give the Visual Critic one checkpointed, ending-only pass instead of grading the take again.
        if (prior.Accepted && !prior.EndingRechecked)
        {
            prior.EndingRechecked = true;
            run.Phase = "ending-recheck";
            SceneDirectorRecovery.Record(state, "prepare", "Check the previous ending again",
                "The last movement could not be verified.", "Checking three ending frames from the same take.",
                "Visual Critic", state.Current - 1);
            return false;
        }
        AskBoundary(run);
        return false;
    }
    private static void AskBoundary(AgentRun run) =>
        Ask(run, "boundary", "The previous clip’s ending movement could not be established from the sampled frames. Review it before starting the next clip. Continuing without a verified ending can repeat or reverse an action.",
            [new("recheck", "Check the ending again"), new("continue", "Continue using the plan · ending unverified"), new("cancel", "Stop here"), new("prompt", "Write a transition prompt")]);

    private static string ApproveVisual(AgentRun run, SceneVideoState state, string label)
    {
        state.Clips[state.Current].VisualAccepted = true;
        state.Clips[state.Current].AudioReviewRequired = state.SpeechReviewEnabled;
        return ReviewChecks(run, state, label);
    }
    private static string ApproveVisualSkipAudio(AgentRun run, SceneVideoState state, string label)
    {
        var clip = state.Clips[state.Current];
        clip.VisualAccepted = true;
        clip.AudioReviewRequired = false;
        clip.KeepOriginalAudio = true;
        clip.StripOriginalVocals = false;
        clip.MuteAllAudio = false;
        clip.RemoveBackgroundAudio = false;
        clip.SpeechAccepted = true;
        clip.AudioDecision = "keep-original";
        return AdvanceClip(run, state, label);
    }
    private static string LanguageName(string code)
    {
        if (code == "none") return "no speech";
        if (code is "auto" or "unknown") return "not specified";
        try { return System.Globalization.CultureInfo.GetCultureInfo(code).EnglishName; }
        catch (System.Globalization.CultureNotFoundException) { return code; }
    }
    private static string SpeechDirection(SceneVideoState state, SceneVideoClip clip) =>
        (Dedicated(state) ? "Off-screen narration will be added separately. Do not generate human speech, dialogue, singing, or lip movements. Preserve only requested background sounds and instrumental music." : state.ExpectedSpeechLanguage == "none" ? "No dialogue, narration, or human speech." :
            "All human speech must be intelligible " + LanguageName(state.ExpectedSpeechLanguage) + ". Do not invent extra dialogue." +
            (clip.NativeSpeechVersion > 0 ? " " + SceneNativeSpeech.Direction : "")) +
        (string.IsNullOrWhiteSpace(clip.SpeechInstruction) ? "" : " Creator's audio correction: " + clip.SpeechInstruction);
    private static bool HasApprovedNativeAudioDecision(SceneVideoClip clip) =>
        clip.AudioDecision is "keep-original" or "strip-vocals" or "silent" or "remove-background";
    private static string AdvanceClip(AgentRun run, SceneVideoState state, string label)
    {
        var reviewed = state.Clips[state.Current];
        if (state.AudioEnabled && state.ProductionEnabled && !reviewed.KeepOriginalAudio &&
            !(reviewed.TimelinePrepared && SceneDirectorPolicy.SharedMix(state)) &&
            (reviewed.ApprovedAudioVersion == null || reviewed.ApprovedAudioVersion != reviewed.AudioPreview?.PreviewVersion)) {
            run.Phase = "clip-audio-plan";
            return SceneDirectorPolicy.SharedMix(state)
                ? "The Audio Engineer is timing this shot against the story and recorded dialogue."
                : "Visuals approved. Preparing this clip’s improved audio for you to hear before continuing.";
        }
        if (reviewed.AudioReviewRequired && !reviewed.KeepOriginalAudio && !(Dedicated(state) ? reviewed.AudioDecision == "replace-with-narration" : reviewed.SpeechAccepted && HasApprovedNativeAudioDecision(reviewed)))
            throw new InvalidOperationException("An explicit audio decision is still required.");
        state.Clips[state.Current].Accepted = true;
        state.Current++;
        if (state.Current == state.Clips.Count)
        {
            if (state.ProductionEnabled)
            {
                if (state.AudioEnabled && state.Clips.All(c => c.KeepOriginalAudio))
                {
                    state.AudioChoice = "original";
                    run.Phase = "finish";
                    run.Status = "running";
                    return "All clips are approved with original audio. Preparing your finished video.";
                }
                run.Phase = state.AudioEnabled ? "audio-plan" : "finish";
                run.Status = "running";
                return state.AudioEnabled ? "All clips are approved. The Director is asking the Audio Engineer to prepare the story soundtrack." : "All clips are approved. Preparing your finished video.";
            }
            run.Status = "completed"; return $"All {state.Clips.Count} clips are ready ({state.Input.TotalSeconds} seconds).";
        }
        run.Phase = "prepare";
        return $"{label} is ready. Continuing from its last frame into the next clip.";
    }
    private async Task<SceneWorkspace> ReadMemory(string workspace, CancellationToken ct)
    {
        // Revision / fact reads may happen from Render or other mailboxes; attribute to Memory when needed.
        if (SceneVideoTrace.CurrentRole != null &&
            !SceneVideoRoles.MayInvoke(SceneVideoTrace.CurrentRole, "Scene Memory"))
        {
            using (SceneVideoTrace.SwitchRole(SceneVideoRoles.Memory))
                return await SceneVideoTrace.InvokeAsync("Scene Memory", "memory", "Recorded facts", "Read story facts",
                    () => memory.GetAsync(workspace, ct));
        }
        return await SceneVideoTrace.InvokeAsync("Scene Memory", "memory", "Recorded facts", "Read story facts",
            () => memory.GetAsync(workspace, ct));
    }
    private async Task<SceneWorkspace?> UnchangedAsync(AgentRun run, SceneVideoState state, CancellationToken ct)
    {
        var workspace = await ReadMemory(run.WorkspaceId, ct);
        if (ScenePromptReducer.Revision(workspace) == state.WorkspaceRevision) return workspace;
        AskConflict(run); return null;
    }
    private async Task SaveBoundaryAsync(string workspaceId, SceneBoundaryObservation boundary, CancellationToken ct)
    {
        if (SceneVideoTrace.CurrentRole != null &&
            !SceneVideoRoles.MayInvoke(SceneVideoTrace.CurrentRole, "Scene Memory"))
        {
            using (SceneVideoTrace.SwitchRole(SceneVideoRoles.Memory))
                await SceneVideoTrace.InvokeAsync("Scene Memory", "memory", "Recorded facts", "Save ending boundary",
                    async () => { await memory.SaveBoundaryAsync(workspaceId, boundary, ct); return 0; });
            return;
        }
        await memory.SaveBoundaryAsync(workspaceId, boundary, ct);
    }
    /// <summary>Writes one confirmed dialogue moment from measured word times. Planned events and story facts stay as they are.</summary>
    private async Task SaveSpeechMomentAsync(AgentRun run, SceneVideoState state, SceneVideoClip clip, CancellationToken ct)
    {
        var words = clip.Speech?.Words;
        if (words is not { Count: > 0 } || string.IsNullOrWhiteSpace(clip.ShotId) || string.IsNullOrWhiteSpace(clip.Speech?.Transcript)) return;
        var start = words.Min(w => w.StartSeconds); var end = words.Max(w => w.EndSeconds);
        if (end <= start || !double.IsFinite(start) || !double.IsFinite(end)) return;
        var workspace = await ReadMemory(run.WorkspaceId, ct);
        if (workspace == null || ScenePromptReducer.Revision(workspace) != state.WorkspaceRevision) return;
        var id = $"{clip.ShotId}-spoken-{RenderKey(run, state)}";
        if (workspace.Prompts?.FirstOrDefault(p => p.Id == clip.ShotId)?.TimedEvents?.Any(e => e.Id == id) == true) return;
        var timing = new SceneTimeRange((long)Math.Round(start * 1000), (long)Math.Round(end * 1000));
        if (timing.End <= timing.Start) return;
        // The raw transcript remains in clip.Speech for review. A wrong take must
        // not become the script used to revoice the next render.
        var heard = clip.Speech!.Transcript.Trim();
        var expected = Dedicated(state) ? clip.NarrationText : SceneSpeechTextReview.Expected(clip, workspace);
        var dialogue = SceneNativeSpeech.IsPlaceholderSpeechText(expected) ? heard : expected!.Trim();
        var description = SceneNativeSpeech.Matches(dialogue, heard)
            ? "Measured spoken line" : "Scripted line with measured timing (transcript differs)";
        if (dialogue.Length > 4000) dialogue = dialogue[..4000];
        var item = new SceneTimedEvent(id, "dialogue", description, timing, [], "confirmed", RenderKey(run, state), dialogue);
        async Task<int> Save() { await memory.SaveTimedEventAsync(run.WorkspaceId, clip.ShotId, state.WorkspaceRevision, item, ct); return 0; }
        if (SceneVideoTrace.CurrentRole != null && !SceneVideoRoles.MayInvoke(SceneVideoTrace.CurrentRole, "Scene Memory"))
        {
            using (SceneVideoTrace.SwitchRole(SceneVideoRoles.Memory))
                await SceneVideoTrace.InvokeAsync("Scene Memory", "memory", "Recorded facts", "Save spoken moment", Save);
        }
        else await memory.SaveTimedEventAsync(run.WorkspaceId, clip.ShotId, state.WorkspaceRevision, item, ct);
        state.WorkspaceRevision = ScenePromptReducer.Revision(await ReadMemory(run.WorkspaceId, ct));
    }
    private async Task InspectVisualCuesAsync(AgentRun run, SceneVideoState state, SceneVideoClip clip, CancellationToken ct)
    {
        try
        {
            var cueFrames = await production!.CueFramesAsync(RenderKey(run, state), ct);
            if (cueFrames is { Frames.Count: >= 2 })
            {
                var expected = Dedicated(state) ? clip.NarrationText : SceneSpeechTextReview.Expected(clip);
                clip.VisualCues = await critic!.InspectCuesAsync(SceneBoundaryGuidance.RenderPrompt(state, clip), cueFrames, expected, ct);
                if (clip.VisualCues is { Cues.Count: > 0 })
                    await SaveVisualCueMomentsAsync(run, state, clip, expected, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Visual cue timing inspection unavailable for {RunId}", run.Id);
        }

        // Merge grounded 3D foley cues when VLM cue inspection found no action-hit foley cues
        var hasActionHits = clip.VisualCues?.Cues.Any(c => string.Equals(c.Kind, "action-hit", StringComparison.OrdinalIgnoreCase)) == true;
        if (!hasActionHits)
        {
            await SyncAndHydrateStage3DTruthAsync(run, state, ct);
            var foleyFrom3D = Stage3DVideoChoreographyCompiler.ExtractGrounded3DFoleyCues(state, state.Current, clip.DurationSeconds);
            if (foleyFrom3D.Count > 0)
            {
                var existingCues = clip.VisualCues?.Cues ?? [];
                clip.VisualCues = new SceneVisualCueReport(
                    existingCues.Concat(foleyFrom3D).OrderBy(c => c.StartSeconds).ToArray(),
                    clip.VisualCues?.Summary ?? "Grounded foley timing derived from Cynelo3D animation.",
                    clip.VisualCues?.Model ?? "cynelo3d-foley-telemetry");
            }
        }
    }

    private async Task SyncAndHydrateStage3DTruthAsync(AgentRun run, SceneVideoState state, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(run.WorkspaceId) || run.WorkspaceId.StartsWith("pending-", StringComparison.Ordinal))
            return;

        if (!string.IsNullOrWhiteSpace(state.Input?.PeerStage3DRunId) && string.IsNullOrWhiteSpace(run.PeerRunId))
        {
            run.PeerRunId = state.Input.PeerStage3DRunId;
            run.PeerScenarioId = "scene-stage-3d";
        }

        var setBlueprints = await memory.ReadSetBlueprintsAsync(run.WorkspaceId, cancellationToken: ct);
        var shotStagings = await memory.ReadShotStagingsAsync(run.WorkspaceId, cancellationToken: ct);

        // 1. If a peer 3D Stage run exists on a pre-story workspace, migrate its verified spatial truth into this story's Scene Memory workspace
        var peerId = run.PeerRunId ?? state.Input?.PeerStage3DRunId;
        if (!string.IsNullOrWhiteSpace(peerId) && (setBlueprints.Count == 0 || shotStagings.Count == 0))
        {
            var peerRun = await runs.GetAsync(peerId, ct);
            if (peerRun != null &&
                !string.IsNullOrWhiteSpace(peerRun.WorkspaceId) &&
                !peerRun.WorkspaceId.StartsWith("pending-", StringComparison.Ordinal) &&
                !string.Equals(peerRun.WorkspaceId, run.WorkspaceId, StringComparison.Ordinal))
            {
                var peerBlueprints = await memory.ReadSetBlueprintsAsync(peerRun.WorkspaceId, cancellationToken: ct);
                foreach (var bp in peerBlueprints)
                    await memory.SaveSetBlueprintAsync(run.WorkspaceId, bp with { WorkspaceId = run.WorkspaceId }, ct);

                var peerProfiles = await memory.ReadEntitySpatialProfilesAsync(peerRun.WorkspaceId, cancellationToken: ct);
                foreach (var pr in peerProfiles)
                    await memory.SaveEntitySpatialProfileAsync(run.WorkspaceId, pr with { WorkspaceId = run.WorkspaceId }, ct);

                var peerStagings = await memory.ReadShotStagingsAsync(peerRun.WorkspaceId, cancellationToken: ct);
                foreach (var st in peerStagings)
                    await memory.SaveShotStagingAsync(run.WorkspaceId, st with { WorkspaceId = run.WorkspaceId }, ct);

                if (graphBridge != null && string.IsNullOrWhiteSpace(peerRun.PeerRunId))
                {
                    await graphBridge.SendAsync(new GraphBridgeEnvelope(
                        Id: Guid.NewGuid().ToString("N"),
                        FromRunId: run.Id,
                        FromScenarioId: run.ScenarioId,
                        FromDirector: SceneVideoRoles.Director,
                        ToRunId: peerRun.Id,
                        ToScenarioId: peerRun.ScenarioId,
                        ToDirector: SceneStage3DRoles.Director,
                        WorkspaceId: run.WorkspaceId,
                        Kind: "handoff",
                        Intent: "video-render-linked",
                        ShotId: null,
                        StageId: state.Input?.Stage3DStageId ?? peerStagings.LastOrDefault()?.StageId,
                        StageRevision: peerStagings.LastOrDefault()?.StageRevision,
                        CapturedPassAssetIds: null,
                        Summary: $"Video Graph linked to 3D Stage and imported verified spatial truth into workspace {run.WorkspaceId}.",
                        SentAt: DateTimeOffset.UtcNow), ct);
                }

                setBlueprints = await memory.ReadSetBlueprintsAsync(run.WorkspaceId, cancellationToken: ct);
                shotStagings = await memory.ReadShotStagingsAsync(run.WorkspaceId, cancellationToken: ct);
            }
        }

        // 2. If Stage3DStageId was passed directly (e.g. from Cynelo3D stage without a peer run yet) and isn't in Scene Memory, hydrate live diagnostics
        var stageId = state.Input?.Stage3DStageId;
        if (!string.IsNullOrWhiteSpace(stageId) &&
            cynelo3d != null &&
            !shotStagings.Any(s => string.Equals(s.StageId, stageId, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var stageJson = await cynelo3d.GetStageAsync(stageId, null, ct);
                var diagBundle = await cynelo3d.GetDiagnosticsAsync(stageId, includeSnapshots: false, null, ct);
                if (stageJson is { ValueKind: System.Text.Json.JsonValueKind.Object } sObj)
                {
                    var doc = JsonElementValues.TryObject(sObj, "document", out var dEl) ? dEl : sObj;
                    int rev = JsonElementValues.ReadInt(sObj, "revision", 1);
                    double dur = JsonElementValues.Read(doc, "durationSec", 10.0);
                    var cams = new List<SceneVerifiedCameraShot>();
                    if (diagBundle.Diagnostics.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        JsonElementValues.TryArray(diagBundle.Diagnostics, "shots", out var dShots))
                    {
                        foreach (var ds in dShots.EnumerateArray())
                        {
                            if (ds.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                            cams.Add(new SceneVerifiedCameraShot(
                                JsonElementValues.ReadString(ds, "shotId", "s1"),
                                JsonElementValues.Read(ds, "startSec", 0),
                                JsonElementValues.Read(ds, "endSec", dur),
                                JsonElementValues.ReadString(ds, "shotSize", "MS"),
                                JsonElementValues.ReadString(ds, "angle", "EyeLevel"),
                                JsonElementValues.ReadString(ds, "movement", "DollyIn"),
                                JsonElementValues.ReadString(ds, "framingMode", "SubjectTrack"),
                                35.0,
                                new(0, 1.5, 4), new(0, 1.2, 0), new(0, 1.5, 3), new(0, 1.2, 0),
                                0, 0,
                                JsonElementValues.ReadStringOrNull(ds, "targetEntityId"),
                                JsonElementValues.ReadString(ds, "measuredMotionDirection"),
                                JsonElementValues.ReadString(ds, "continuityIn", "Cut"),
                                JsonElementValues.ReadNullable(ds, "transitionDurationSec"),
                                JsonElementValues.ReadStringOrNull(ds, "screenTrajectorySummary")));
                        }
                    }

                    var transforms = new List<SceneEntityShotTransform>();
                    if (diagBundle.Diagnostics.ValueKind == JsonValueKind.Object &&
                        JsonElementValues.TryArray(diagBundle.Diagnostics, "entities", out var entities))
                    {
                        foreach (var entity in entities.EnumerateArray())
                        {
                            if (entity.ValueKind != JsonValueKind.Object || SceneMotionPath.Read(entity) is not { } path) continue;
                            var id = JsonElementValues.ReadString(entity, "entityId");
                            if (string.IsNullOrWhiteSpace(id)) continue;
                            transforms.Add(new(id, JsonElementValues.ReadString(entity, "name", id),
                                path[0].Position, 0, path[^1].Position, 0, "unknown", null, null, null, null, path));
                        }
                    }
                    var liveStaging = new SceneShotStaging(
                        run.WorkspaceId,
                        $"stage_{stageId}",
                        stageId,
                        rev,
                        dur,
                        1,
                        90,
                        transforms,
                        cams,
                        null,
                        "Hydrated live Cynelo3D stage choreography",
                        DateTimeOffset.UtcNow);
                    await memory.SaveShotStagingAsync(run.WorkspaceId, liveStaging, ct);
                    shotStagings = await memory.ReadShotStagingsAsync(run.WorkspaceId, cancellationToken: ct);
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Live Cynelo3D stage hydration unavailable for stage {StageId}", stageId);
            }
        }

        state.VerifiedSetBlueprints = setBlueprints.Count > 0 ? setBlueprints : null;
        state.VerifiedShotStagings = shotStagings.Count > 0 ? shotStagings : null;
    }

    /// <summary>Persists observed lip-sync dialogue and action-hit SFX timing into Scene Memory.</summary>
    private async Task SaveVisualCueMomentsAsync(AgentRun run, SceneVideoState state, SceneVideoClip clip, string? expectedDialogue, CancellationToken ct)
    {
        if (clip.VisualCues is not { Cues.Count: > 0 } || string.IsNullOrWhiteSpace(clip.ShotId)) return;
        var workspace = await ReadMemory(run.WorkspaceId, ct);
        if (workspace == null || ScenePromptReducer.Revision(workspace) != state.WorkspaceRevision) return;
        var shot = workspace.Prompts?.FirstOrDefault(p => p.Id == clip.ShotId);
        if (shot == null) return;

        var renderKey = RenderKey(run, state);
        var hasWords = clip.Speech?.Words is { Count: > 0 } && clip.SpeechVerified == true;
        var maxSec = Math.Max(0.5, clip.DurationSeconds);

        async Task SaveEventAsync(SceneTimedEvent item)
        {
            async Task<int> Write() { await memory.SaveTimedEventAsync(run.WorkspaceId, clip.ShotId, state.WorkspaceRevision, item, ct); return 0; }
            if (SceneVideoTrace.CurrentRole != null && !SceneVideoRoles.MayInvoke(SceneVideoTrace.CurrentRole, "Scene Memory"))
            {
                using (SceneVideoTrace.SwitchRole(SceneVideoRoles.Memory))
                    await SceneVideoTrace.InvokeAsync("Scene Memory", "memory", "Recorded facts", "Save observed cue timing", Write);
            }
            else
            {
                await memory.SaveTimedEventAsync(run.WorkspaceId, clip.ShotId, state.WorkspaceRevision, item, ct);
            }
            state.WorkspaceRevision = ScenePromptReducer.Revision(await ReadMemory(run.WorkspaceId, ct));
        }

        if (!hasWords && !string.IsNullOrWhiteSpace(expectedDialogue))
        {
            var lipCues = clip.VisualCues.Cues.Where(c => c.Kind == "lip-sync").OrderBy(c => c.StartSeconds).ToArray();
            if (lipCues.Length > 0)
            {
                var startSec = Math.Clamp(lipCues[0].StartSeconds, 0, maxSec - 0.25);
                var endSec = Math.Clamp(Math.Max(startSec + 0.25, lipCues[^1].EndSeconds), startSec + 0.25, maxSec);
                var timing = new SceneTimeRange((long)Math.Round(startSec * 1000.0), (long)Math.Round(endSec * 1000.0));
                var dlgId = $"{clip.ShotId}-lipsync-{renderKey}";
                if (shot.TimedEvents?.Any(e => e.Id == dlgId) != true)
                {
                    var item = new SceneTimedEvent(dlgId, "dialogue", lipCues[0].Description, timing, [], "confirmed", renderKey,
                        expectedDialogue.Length > 4000 ? expectedDialogue[..4000] : expectedDialogue);
                    await SaveEventAsync(item);
                }
            }
        }

        var hits = clip.VisualCues.Cues.Where(c => c.Kind is "action-hit").OrderBy(c => c.StartSeconds).Take(4).ToArray();
        for (var i = 0; i < hits.Length; i++)
        {
            var hit = hits[i];
            var startSec = Math.Clamp(hit.StartSeconds, 0, maxSec - 0.25);
            var endSec = Math.Clamp(Math.Max(startSec + 0.25, hit.EndSeconds), startSec + 0.25, maxSec);
            var timing = new SceneTimeRange((long)Math.Round(startSec * 1000.0), (long)Math.Round(endSec * 1000.0));
            var sfxId = $"{clip.ShotId}-sfx-{renderKey}-{i + 1}";
            if (shot.TimedEvents?.Any(e => e.Id == sfxId) == true) continue;
            var item = new SceneTimedEvent(sfxId, "sound", hit.Description, timing, [], "confirmed", renderKey);
            await SaveEventAsync(item);
        }
    }
    private async Task<SceneNarrationPlan> NarrationPlanAsync(AgentRun run, SceneVideoState state, CancellationToken ct)
    {
        var count = run.Phase == "clip-audio-plan" ? state.Current + 1 : state.Clips.Count;
        var clips = state.Clips.Take(count).ToArray();
        var workspace = await ReadMemory(run.WorkspaceId, ct);
        var windows = clips.Select(c =>
        {
            var planned = SceneNarrationPace.PlannedDialogue(workspace, c.ShotId);
            var confirmed = SceneNarrationPace.ConfirmedDialogue(workspace, c.ShotId, $"{c.ShotId}-{c.RenderAttempt}");
            var window = SceneNarrationPace.Window(c.Speech?.Words, planned ?? (c.Speech?.Words is { Count: > 0 } ? null : confirmed), state.NarrationPaceOverride);
            // If Visual Critic + Audio Engineer anchored a lip-sync onset and no measured speech words override it, honor the lip-sync start.
            var lipSync = c.TimelineCues?.Cues.FirstOrDefault(q => q.TrackKind == "speech" && q.SyncAnchor?.Mode == "lip-sync");
            if (lipSync != null && c.Speech?.Words is not { Count: > 0 } && planned == null)
            {
                var startSec = Math.Round(lipSync.StartMs / 1000.0, 3);
                var targetSec = lipSync.DurationMs > 0 ? Math.Round(lipSync.DurationMs / 1000.0, 3) : window.TargetSeconds;
                return window with { StartSeconds = startSec, TargetSeconds = targetSec };
            }
            return window;
        }).ToArray();
        return new(state.NarrationModel, state.NarrationModel == "kokoro" ? "af_heart" : state.NarrationModel == "voxcpm2" ? "alloy" : "configured", "en",
            clips.Select(c => c.StripOriginalVocals ? "" : (c.NarrationText ?? "")).ToArray(), windows, state.NarrationSoftness, state.NarrationAccent);
    }
    private static void AskConflict(AgentRun run) => Ask(run, "conflict",
        "Scene Memory changed outside this run. Cancel this run and start a new sequence from the updated scene to avoid mixing continuity versions.",
        [new("cancel", "Cancel this run")]);
    private async Task<string> ResumeAsync(AgentRun run, SceneVideoState state, CancellationToken ct)
    {
        var reply = run.Reply!; var question = run.Question!;
        if (reply.Choice == "cancel") {
            // A boundary stop is only a stop. Typed words belong to the prompt choice.
            var keepWords = question.Kind != "boundary" && !string.IsNullOrWhiteSpace(reply.Text);
            if (keepWords) state.HumanNotes.Add(reply.Text!.Trim());
            run.Status = "cancelled"; run.Question = null; run.Reply = null;
            return keepWords ? "Cancelled at your request. " + reply.Text!.Trim().Truncate(500) : "Cancelled at your request.";
        }
        if (question.Kind == "boundary" && string.IsNullOrWhiteSpace(reply.Choice)) {
            run.Status = "waiting"; run.Reply = null;
            return "Choose an ending action. Words alone were not applied.";
        }
        if (question.Kind == "boundary" && reply.Choice == "prompt" && string.IsNullOrWhiteSpace(reply.Text)) {
            run.Status = "waiting"; run.Reply = null;
            return "Enter a transition prompt. An empty prompt was not applied.";
        }
        if (question.Kind == "conflict")
        { run.Status = "waiting"; run.Reply = null; return question.Prompt; }
        if (run.Phase == "plan-review" && question.Kind is "retry" or "planning-retry") {
            if (reply.Choice == "retry" && string.IsNullOrWhiteSpace(reply.Text) && IsDefaultReplacement(state))
            {
                run.Question = null;
                run.Reply = null;
                run.Status = "running";
                return ResolveSavedRetake(run, state);
            }
            var failed = state.Clips[state.ReviewIndex];
            if (reply.Choice == "revise-shot" && (string.IsNullOrWhiteSpace(reply.Text) || reply.Text.Length > 6000)) {
                run.Reply = null; run.Status = "waiting";
                run.Question = question with { Id = Guid.NewGuid().ToString("N"), Choices = PlanningChoicesFor(run, state.PlanProblem),
                    Prompt = "Enter replacement instructions for this shot (up to 6,000 characters), then choose Revise this shot’s instructions. Earlier checked shots and narration are kept." };
                return "Waiting for revised shot instructions; no model or render was started.";
            }
            if (reply.Choice == "continue-plan") {
                var virtualWorkspace = state.ReviewWorkspace!;
                var scoped = SceneVideoMemoryScope.Select(virtualWorkspace, state, state.ReviewIndex);
                if (state.PlanCheckpoint == null) await interpreter.ResetAsync(scoped, failed.Prompt, state.Model, ct);
                var namedParticipants = scoped.Entities
                    .Where(e => SceneVideoPromptBuilder.NamesEntity(failed.Prompt, e))
                    .Take(20)
                    .Select(e => e.Id)
                    .ToArray();
                var evidence = failed.Prompt.Truncate(Math.Min(failed.Prompt.Length, 1000));
                var fallbackEvents = namedParticipants.Length > 0
                    ? new[] { new ScenePromptEvent(failed.Prompt.Truncate(Math.Min(failed.Prompt.Length, 240)), namedParticipants, evidence, "occurred") }
                    : Array.Empty<ScenePromptEvent>();
                var fallbackExtraction = new ScenePromptExtraction([], [], [], fallbackEvents);
                run.Question = null; run.Reply = null; run.Status = "running";
                CommitReviewedClip(run, state, virtualWorkspace, scoped, failed, fallbackExtraction);
                return "Continuing with basic cast links for this shot. No video has been submitted yet.";
            }
            if (reply.Choice is "retry" or "reset-plan" or "revise-shot") {
                var scoped = SceneVideoMemoryScope.Select(state.ReviewWorkspace!, state, state.ReviewIndex);
                var stalledSemanticRetry = reply.Choice == "retry"
                    && run.Failures >= 2
                    && state.PlanProblem is { Code: null }
                    && !state.PlanProblem.Issues.Any(i => i.Contains("time limit", StringComparison.OrdinalIgnoreCase));
                if (reply.Choice != "retry" || stalledSemanticRetry)
                {
                    if (state.PlanCheckpoint == null) await interpreter.ResetAsync(scoped, failed.Prompt, state.Model, ct);
                    ClearPlanRecovery(state);
                }
                if (reply.Choice == "revise-shot") {
                    failed.Prompt = reply.Text!.Trim(); failed.Preview = null; failed.PlanDetails = null;
                    state.PlanReviewed = false;
                }
                state.PlanProblem = null;
            }
        }
        if (question.Kind == "dialogue-review" &&
            (state.DialogueReview == null || !state.DialogueReview.Apply(state, reply)))
        {
            run.Status = "waiting";
            run.Reply = null;
            run.Question = question with { Id = Guid.NewGuid().ToString("N"),
                Prompt = "Choose an action. To edit, enter the spoken words only, one line at a time, without tags." };
            return run.Question.Prompt;
        }
        var answer = question.Choices.FirstOrDefault(c => c.Id == reply.Choice)?.Label ?? "";
        // Boundary words ride only with the prompt choice. The other ending actions stay plain.
        if ((question.Kind != "boundary" || reply.Choice == "prompt") && !string.IsNullOrWhiteSpace(reply.Text))
            answer += "\n" + reply.Text;
        state.HumanNotes.Add(answer);
        if (state.HumanNotes.Count > 100) state.HumanNotes.RemoveAt(0);
        if (state.AudioEnabled && question.Kind is "audio-review" or "clip-audio-review" or "speech-review" &&
            !string.IsNullOrWhiteSpace(reply.Text) && reply.Choice is not ("balance" or "correct"))
        {
            SceneAudioInstructionPlan instructionPlan;
            using (SceneVideoTrace.SwitchRole(SceneVideoRoles.AudioEngineer))
                instructionPlan = await audio!.InterpretInstructionAsync(
                    reply.Text.Trim(), question.Kind, state.Input.Prompt,
                    Math.Min(state.Current + 1, Math.Max(1, state.Clips.Count)), Math.Max(1, state.Clips.Count), state.Model, ct);
            if (instructionPlan.Action is "remove-all-audio" or "remove-speech" or "remove-background")
            {
                state.PendingAudioInstruction = new(instructionPlan.Action, instructionPlan.Scope, instructionPlan.Summary, question.Kind);
                run.Phase = "audio-edit";
                if (run.Question?.Id == question.Id) run.Question = null;
                run.Reply = null;
                return $"Routing your audio instruction to Audio Engineer: {instructionPlan.Summary}";
            }
            if (instructionPlan.Action == "keep-original")
            {
                if (run.Question?.Id == question.Id) run.Question = null;
                run.Reply = null;
                if (question.Kind == "audio-review")
                {
                    state.AudioChoice = "original";
                    run.Phase = "finish";
                    return "Keeping original audio as requested. Preparing your finished video.";
                }
                if (state.Current < state.Clips.Count)
                {
                    var target = state.Clips[state.Current];
                    target.KeepOriginalAudio = true;
                    target.StripOriginalVocals = false;
                    target.MuteAllAudio = false;
                    target.RemoveBackgroundAudio = false;
                    target.AudioDecision = "keep-original";
                    target.ApprovedAudioVersion = null;
                    if (!Dedicated(state)) target.SpeechAccepted = true;
                    return AdvanceClip(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}");
                }
            }
        }
        if (question.Kind is "retry" or "planning-retry" or "timeout" or "render-failed" or "continue" or "continuity" or "audio-review" or "clip-audio-review" or "speech-review" or "speech-intent" or "narration-language" or "narration-review" or "narration-background" && string.IsNullOrWhiteSpace(reply.Choice))
        {
            run.Status = "waiting"; run.Reply = null;
            const string note = " Your note was recorded. Choose one of the actions above to resume.";
            run.Question = question with { Id = Guid.NewGuid().ToString("N"), Prompt = question.Prompt.Contains(note) ? question.Prompt : question.Prompt + note };
            return "Your note was recorded; the workflow is still paused.";
        }
        if (reply.Choice == "restart" && question.Kind is "retry" or "timeout" &&
            run.Phase is "submit" or "poll" && state.Current < state.Clips.Count) {
            // Save this phase before the external reset. A lost response repeats one idempotent reset, not another render.
            run.Phase = "reset-render"; run.Question = null; run.Reply = null;
            return $"Restart requested for clip {state.Current + 1}. Earlier clips will be kept.";
        }
        switch (question.Kind)
        {
            case "narration-review":
                if (reply.Choice is "approve" or "approve-cloud" or "approve-voxcpm" && SceneNarrationPace.TryVoiceSettings(reply.Text, out var softness, out var accent, out var paceOverride)) {
                    state.NarrationModel = reply.Choice == "approve-cloud" ? "eleven_multilingual_v2" : reply.Choice == "approve-voxcpm" ? "voxcpm2" : "kokoro";
                    state.NarrationSoftness = softness;
                    state.NarrationAccent = string.IsNullOrWhiteSpace(accent) ? null : accent.Trim();
                    state.NarrationPaceOverride = paceOverride;
                    await AskBackground(run, state, "narration-approved", ct);
                } else {
                    state.Clarifications = (state.Clarifications + "\nNarration correction: " + answer).TakeLastText(12000);
                    run.Phase = "narration-plan";
                }
                break;
            case "narration-background":
                if (reply.Choice is not ("preserve" or "matching" or "matching-clean")) throw new InvalidOperationException("Choose a background music option.");
                bool matchingReady;
                using (SceneVideoTrace.SwitchRole(SceneVideoRoles.AudioEngineer))
                    matchingReady = await production!.MatchingMusicAvailableAsync(ct);
                if ((reply.Choice is "matching" or "matching-clean") && !matchingReady) {
                    await AskBackground(run, state, state.BackgroundReturnPhase!, ct); break;
                }
                if (state.Clips.Any(c => c.ApprovedAudioVersion != null) && state.AudioPlan?.ContinuousMusic == true &&
                    ((reply.Choice == "preserve" ? "preserve" : "matching") != state.BackgroundMusic ||
                     (reply.Choice == "matching-clean" ? "clean" : "close") != state.MusicProfile))
                    throw new InvalidOperationException("The shared music theme is already approved. Keep this theme when continuing the story.");
                state.BackgroundMusic = reply.Choice == "preserve" ? "preserve" : "matching";
                state.MusicProfile = reply.Choice == "matching-clean" ? "clean" : "close";
                run.Phase = state.BackgroundReturnPhase!; state.BackgroundReturnPhase = null;
                if (run.Phase == "narration-approved") {
                    run.Phase = state.NarrationReturnPhase!; state.NarrationReturnPhase = null;
                    if (run.Phase == "review-wait") {
                        state.Clips[state.Current].AudioDecision = "replace-with-narration";
                        state.Clips[state.Current].SpeechAccepted = false;
                        ReviewChecks(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}");
                    }
                }
                break;
            case "narration-language":
                if (reply.Choice == "english") { state.RestoreOriginalNarration = false; state.ExpectedSpeechLanguage = "en"; state.Clarifications = (state.Clarifications + "\nCreator explicitly requests English narration; translate supplied narration to English for approval.").TakeLastText(12000); run.Phase = "narration-plan"; }
                else if (reply.Choice == "native") { state.Input = state.Input with { NarrationMode = "native" }; run.Phase = state.NarrationReturnPhase ?? "plan-review"; state.NarrationReturnPhase = null; if (run.Phase == "review-wait") ReviewChecks(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}"); }
                else throw new InvalidOperationException("Choose a narration mode.");
                break;
            case "speech-intent": case "speech-review":
                if (question.Kind == "speech-review" && reply.Choice == "strip-vocals" && state.AudioEnabled) {
                    state.Clips[state.Current].StripOriginalVocals = true;
                    state.Clips[state.Current].SpeechDiagnosis = "hallucinated-speech";
                    run.Phase = "speech-repair"; break;
                }
                if (question.Kind == "speech-review" && reply.Choice == "adr-repair" && state.AudioEnabled) {
                    state.Clips[state.Current].SpeechDiagnosis = "mismatched-dialogue";
                    run.Phase = "speech-repair"; break;
                }
                if (question.Kind == "speech-review" && reply.Choice == "replace" && Dedicated(state)) {
                    state.Clips[state.Current].AudioDecision = "replace-with-narration";
                    ReviewChecks(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}"); break;
                }
                if (question.Kind == "speech-review" && reply.Choice == "narration" && state.AudioEnabled) {
                    state.Input = state.Input with { NarrationMode = "dedicated" };
                    state.RestoreOriginalNarration = true;
                    state.NarrationReturnPhase = "review-wait"; run.Phase = "narration-plan"; break;
                }
                if (question.Kind == "speech-review" && reply.Choice == "recheck") { state.Clips[state.Current].Speech = null; state.Clips[state.Current].SpeechAccepted = false; state.Clips[state.Current].SpeechVerified = null; state.Clips[state.Current].SpeechDiagnosis = null; state.Clips[state.Current].StripOriginalVocals = false; state.Clips[state.Current].AudioDecision = null; run.Phase = "speech-check"; break; }
                // Durable skip: keep transcript evidence, drop clocks, do not re-ask for timing alone.
                // Cynelo accepts skip-timing, continue-untimed, or continue for the same advance.
                if (question.Kind == "speech-review" && SceneSpeechTiming.IsSkipChoice(reply.Choice)) {
                    var timed = state.Clips[state.Current];
                    timed.Speech = SceneSpeechTiming.MarkSkipped(timed.Speech);
                    timed.SpeechAccepted = true;
                    timed.AudioDecision = "keep-original";
                    ReviewChecks(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}"); break;
                }
                if (question.Kind == "speech-review" && reply.Choice == "accept") {
                    state.Clips[state.Current].SpeechAccepted = true;
                    state.Clips[state.Current].AudioDecision = "keep-original";
                    ReviewChecks(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}"); break;
                }
                var language = reply.Choice switch { "english" => "en", "none" => "none", "correct" when !string.IsNullOrWhiteSpace(reply.Text) =>
                    await IdentifySpeechLanguage("Human correction: " + reply.Text, state.Model, ct), _ => "unknown" };
                if (language is "unknown" or "auto") {
                    run.Status = "waiting"; run.Reply = null;
                    run.Question = question with { Id = Guid.NewGuid().ToString("N"), Prompt = "Enter the intended spoken language, for example Persian or Spanish, and optionally the exact dialogue. Then choose the correction action." };
                    return "The language is still unclear; no render was submitted.";
                }
                state.ExpectedSpeechLanguage = language;
                if (question.Kind == "speech-review") {
                    var target = state.Clips[state.Current];
                    if (target.SpeechRetries >= 2) throw new InvalidOperationException("Speech correction limit reached.");
                    target.ReplacesJobKey = RenderKey(run, state);
                    target.SpeechInstruction = reply.Text?.Truncate(2000);
                    target.SpeechRetries++; target.RenderAttempt++; target.NativeSpeechVersion = 1; ResetRender(target);
                    target.AudioDecision = null; target.AudioReviewRequired = false; target.SpeechVerified = null;
                    target.ChecksVersion = 1; target.Speech = null; target.Continuity = null; target.Accepted = false; target.VisualAccepted = false; target.SpeechAccepted = false;
                    target.VideoUrl = null; target.LastFrameUrl = null; target.Status = "ready"; run.Phase = "submit";
                } else { state.Clarifications = (state.Clarifications + "\nSpoken language: " + LanguageName(language) + ". " + reply.Text).TakeLastText(12000); run.Phase = "plan"; }
                break;
            case "clip-audio-review":
                var audioClip = state.Clips[state.Current];
                if (reply.Choice == "balance" && Dedicated(state)) {
                    var settings = JsonSerializer.Deserialize<MixReply>(reply.Text ?? "", new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                        ?? throw new InvalidOperationException("Choose valid audio levels.");
                    if (!double.IsFinite(settings.SpeechDb) || !double.IsFinite(settings.MusicDb) || settings.SpeechDb is < -18 or > 6 || settings.MusicDb is < -18 or > 6)
                        throw new InvalidOperationException("Audio levels must be between -18 and +6 dB.");
                    if (state.Clips.Any(c => c.ApprovedAudioVersion != null) && settings.ContinuousMusic != state.AudioPlan?.ContinuousMusic)
                        throw new InvalidOperationException("Keep the approved music continuity setting for this story.");
                    state.Mix = new(settings.SpeechDb, settings.MusicDb);
                    state.MusicContinuity = settings.ContinuousMusic;
                    run.Phase = "clip-audio-plan"; break;
                }
                if (reply.Choice == "music" && Dedicated(state)) { await AskBackground(run, state, "clip-audio-plan", ct); break; }
                if (reply.Choice == "retry") { run.Phase = "clip-audio-process"; break; }
                if (reply.Choice == "keep-original") {
                    audioClip.KeepOriginalAudio = true;
                    audioClip.StripOriginalVocals = false;
                    audioClip.MuteAllAudio = false;
                    audioClip.RemoveBackgroundAudio = false;
                    audioClip.AudioDecision = "keep-original";
                    audioClip.ApprovedAudioVersion = null;
                    if (!Dedicated(state)) audioClip.SpeechAccepted = true;
                    AdvanceClip(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}");
                    break;
                }
                if (reply.Choice == "narration" && Dedicated(state)) {
                    audioClip.AudioPreview = null; audioClip.AudioPreviewReview = null;
                    state.Clarifications = (state.Clarifications + "\nNarration correction: " + answer).TakeLastText(12000);
                    state.NarrationReturnPhase = "review-wait"; run.Phase = "narration-plan"; break;
                }
                if (reply.Choice != "approve" || audioClip.AudioPreview is not { ImprovedAvailable: true, PreviewVersion: not null })
                    throw new InvalidOperationException("An available audio preview must be explicitly approved.");
                audioClip.ApprovedAudioVersion = audioClip.AudioPreview.PreviewVersion;
                audioClip.AudioDecision = audioClip.MuteAllAudio ? "silent"
                    : Dedicated(state) ? "replace-with-narration"
                    : audioClip.StripOriginalVocals ? "strip-vocals"
                    : audioClip.RemoveBackgroundAudio ? "remove-background"
                    : "keep-original";
                if (!Dedicated(state)) audioClip.SpeechAccepted = true;
                AdvanceClip(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}");
                break;
            case "audio-review":
                if (reply.Choice == "narration" && Dedicated(state)) {
                    state.Clarifications = (state.Clarifications + "\nNarration correction: " + answer).TakeLastText(12000);
                    state.NarrationReturnPhase = "audio-plan"; run.Phase = "narration-plan"; break;
                }
                if (reply.Choice == "retry") { run.Phase = "audio-process"; break; }
                if (reply.Choice != "original" && !(reply.Choice == "improved" && state.AudioDraft?.ImprovedAvailable == true))
                    throw new InvalidOperationException("Choose an available audio version.");
                state.AudioChoice = reply.Choice; run.Phase = "finish"; break;
            case "dialogue-review":
                run.Phase = "plan";
                break;
            case "planning": case "clarification":
                // A waiting question from the previous host version has no saved draft.
                // Count the requested retry as the repair and lock the lines immediately.
                if (question.Kind == "planning" && reply.Choice == "revise" &&
                    question.Prompt.StartsWith("The plan changed or omitted the requested spoken words.", StringComparison.Ordinal))
                    state.DialogueRepairAttempted = true;
                state.Clarifications = (state.Clarifications + "\n" + answer).TakeLastText(12000); break;
            case "review":
                if (reply.Choice == "approve" && string.IsNullOrWhiteSpace(reply.Text)) state.PlanReviewed = true;
                else {
                    var revised = SceneNativeSpeech.Lines(reply.Text ?? "");
                    if (revised.Count > 0 && state.DialogueOverride is { Length: > 0 }) state.DialogueOverride = revised.ToArray();
                    state.Clarifications = (state.Clarifications + "\n" + answer).TakeLastText(12000);
                    run.Phase = "plan";
                }
                break;
            case "boundary":
                if (reply.Choice is "continue" or "prompt") {
                    state.Clips[state.Current].BoundaryBypass = true;
                    // Only the prompt choice instructs the next clip. The other actions do not carry typed words.
                    state.Clips[state.Current].BoundaryNote = reply.Choice == "prompt" ? reply.Text!.Trim().Truncate(2000) : null;
                }
                else if (reply.Choice == "recheck") {
                    // An existing paused run gets the same bounded check, without another pass in prepare.
                    run.Question = null;
                    run.Reply = null;
                    return await RecheckEndingAsync(run, state, ct);
                } else throw new InvalidOperationException("Choose how to continue from the saved ending.");
                run.Phase = "prepare"; break;
            case "continuity":
                if (state.Input.FilmQuality == true && reply.Choice?.StartsWith("use-take-", StringComparison.Ordinal) == true) {
                    var target = state.Clips[state.Current];
                    var saved = target.Takes.Single(t => t.Attempt != target.RenderAttempt && reply.Choice == $"use-take-{t.Attempt}");
                    target.PendingTake = saved.Attempt;
                    run.Phase = "restore-take"; break;
                }
                if (reply.Choice == "recheck") {
                    if (state.Input.FilmQuality == true) state.Clips[state.Current].VisualRechecks++;
                    run.Phase = "critic"; break;
                }
                if (reply.Choice == "improve-visuals" && state.Retake == null) {
                    var target = state.Clips[state.Current];
                    if (target.VisualRetries >= 2) throw new InvalidOperationException("Visual correction limit reached.");
                    var reviewSummary = (target.Continuity?.Summary ?? "").Trim();
                    var reviewConcerns = (target.Continuity?.Concerns ?? [])
                        .Where(c => !string.IsNullOrWhiteSpace(c))
                        .Select(c => c.Trim())
                        .ToArray();
                    var creatorNotes = string.IsNullOrWhiteSpace(reply.Text) ? null : reply.Text.Trim().Truncate(2000);
                    target.VisualRevisionContext = new(reviewSummary, reviewConcerns, creatorNotes);
                    var correctionParts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(reviewSummary)) correctionParts.Add(reviewSummary);
                    correctionParts.AddRange(reviewConcerns);
                    if (!string.IsNullOrWhiteSpace(creatorNotes)) correctionParts.Add("Creator direction: " + creatorNotes);
                    target.TransitionCorrection = string.Join("; ", correctionParts).Truncate(2000);
                    StartVisualRetry(run, state, target); run.Phase = "visual-revise";
                    break;
                }
                if (reply.Choice == "regenerate") {
                    var target = state.Clips[state.Current];
                    if (target.VisualRetries >= 2) throw new InvalidOperationException("Visual correction limit reached.");
                    var concerns = (target.Continuity?.Concerns ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
                    // Creator text is a requirement, never part of the critic's untrusted evidence.
                    var correction = reply.Text?.Trim();
                    // A pre-upgrade retake put the creator's words at the end of the critic evidence.
                    // Recover only a verbatim match against this single shot's recorded human reply.
                    if (string.IsNullOrEmpty(correction) && state.Retake != null && target.RetakeInstruction == null &&
                        target.TransitionCorrection is { Length: > 0 } previous)
                    {
                        var prefix = question.Choices.First(c => c.Id == "regenerate").Label + "\n";
                        var last = state.HumanNotes.LastOrDefault(n => n.StartsWith(prefix, StringComparison.Ordinal));
                        if (last != null && last[prefix.Length..].Trim() is { Length: > 0 } words &&
                            (previous == words || previous.EndsWith("; " + words, StringComparison.Ordinal)))
                            correction = words;
                    }
                    // A failed visual check supersedes an earlier prediction about the same request.
                    if (SceneDirectorRecovery.FailedVisibilityRequest(state, target) &&
                        (string.IsNullOrWhiteSpace(correction) || correction == target.RetakeInstruction))
                    {
                        if (await UnchangedAsync(run, state, ct) == null) return "Scene Memory changed before regeneration.";
                        ProtectRetakeEnding(state, target);
                        StartVisualRetry(run, state, target);
                        run.Phase = "submit";
                        break;
                    }
                    // Retry a missing preflight on older takes, even if the creator kept the same note.
                    if (string.IsNullOrWhiteSpace(correction) && state.Retake != null && target.RetakeFraming == null)
                        correction = target.RetakeInstruction;
                    if (!string.IsNullOrWhiteSpace(correction))
                    {
                        if (state.Retake != null && correction.Length > 500)
                        {
                            Ask(run, "continuity", "Shorten your replacement instruction to 500 characters.", question.Choices);
                            return run.Question!.Prompt;
                        }
                        target.RetakeInstruction = correction;
                        target.RetakeFraming = null;
                        if (state.Retake != null)
                        {
                            var workspace = await UnchangedAsync(run, state, ct);
                            if (workspace == null) return "Scene Memory changed before regeneration.";
                            state.NextFilmAnchor = null;
                            await LoadNextFilmAnchorAsync(run, state, workspace, ct);
                            SceneRetakeComposition.Plan(state, target);
                        }
                    }
                    target.TransitionCorrection = string.Join("; ", concerns).Truncate(2000);
                    target.VisualRevisionContext = null;
                    StartVisualRetry(run, state, target); run.Phase = "submit";
                    break;
                }
                if (reply.Choice == "accept-skip-audio" && (state.SpeechReviewEnabled || state.AudioEnabled))
                {
                    ApproveVisualSkipAudio(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}");
                    break;
                }
                if (reply.Choice != "accept") throw new InvalidOperationException("Explicit acceptance is required.");
                ApproveVisual(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}"); break;
            case "timeout": state.Clips[state.Current].WaitExtendedAt = DateTimeOffset.UtcNow; break;
            case "render-failed":
                state.Clips[state.Current].RenderAttempt++; ResetRender(state.Clips[state.Current]); run.Phase = "submit"; break;
            case "retry":
                // Default retry clears the question and re-runs the phase.
                // keep-original bypasses a failing soundtrack step without looping.
                if (reply.Choice == "keep-original") {
                    if (run.Phase == "audio-process") {
                        state.AudioChoice = "original";
                        run.Phase = "finish";
                    }
                    else if (run.Phase == "clip-audio-process" && state.Current < state.Clips.Count) {
                        var clip = state.Clips[state.Current];
                        clip.KeepOriginalAudio = true;
                        clip.StripOriginalVocals = false;
                        clip.MuteAllAudio = false;
                        clip.RemoveBackgroundAudio = false;
                        clip.AudioDecision = "keep-original";
                        if (!Dedicated(state)) clip.SpeechAccepted = true;
                        AdvanceClip(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}");
                    }
                }
                // continue / skip-timing / continue-untimed unstick speech clocks without looping (CLRM-48/49).
                else if (SceneSpeechTiming.IsSkipChoice(reply.Choice) && state.Current < state.Clips.Count) {
                    var clip = state.Clips[state.Current];
                    clip.Speech = SceneSpeechTiming.MarkSkipped(clip.Speech);
                    if (clip.VisualAccepted) {
                        clip.SpeechAccepted = true;
                        if (!Dedicated(state)) clip.AudioDecision ??= "keep-original";
                        ReviewChecks(run, state, $"Clip {state.Current + 1}/{state.Clips.Count}");
                    }
                    else run.Phase = "speech-check";
                }
                else if (reply.Choice == "regenerate" && state.Current < state.Clips.Count) {
                    var target = state.Clips[state.Current];
                    if (target.SpeechRetries >= 2) throw new InvalidOperationException("Speech correction limit reached.");
                    target.ReplacesJobKey = RenderKey(run, state);
                    target.SpeechRetries++; target.RenderAttempt++;
                    ResetRender(target);
                    target.ChecksVersion = Math.Max(target.ChecksVersion, 1);
                    target.Speech = null; target.Continuity = null; target.Accepted = false;
                    target.VisualAccepted = false; target.SpeechAccepted = false; target.SpeechVerified = null;
                    target.AudioDecision = null; target.AudioReviewRequired = false;
                    target.VideoUrl = null; target.LastFrameUrl = null; target.Status = "ready"; run.Phase = "submit";
                }
                break;
        }
        if (run.Question?.Id == question.Id) run.Question = null;
        run.Reply = null;
        await Task.CompletedTask;
        return "Your answer was saved. Resuming from the last completed step.";
    }
    private async Task<SceneWorkspace> SeedStarterReferencesAsync(SceneVideoState state, SceneWorkspace workspace, CancellationToken ct)
    {
        if (state.Input.References is not { Count: > 0 })
        {
            state.ReferencesSeeded = true;
            return workspace;
        }
        var starterIds = new HashSet<string>(state.StarterEntityIds, StringComparer.Ordinal);
        foreach (var item in state.Input.References)
        {
            var instanceKey = !string.IsNullOrWhiteSpace(item.InstanceKey)
                ? item.InstanceKey.Trim()
                : $"starter-{item.Kind.ToLowerInvariant()}-{StarterSlug(item.Name)}";
            var assetId = !string.IsNullOrWhiteSpace(item.AssetId) ? item.AssetId.Trim() : instanceKey;
            var defaults = new SortedDictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < item.ReferenceImageIds.Count && i < 3; i++)
                defaults[$"cynelo_reference_image_{i + 1}"] = item.ReferenceImageIds[i];
            if (!string.IsNullOrWhiteSpace(item.Description))
                defaults["description"] = item.Description.Trim();
            if (!string.IsNullOrWhiteSpace(item.VersionId))
                defaults["cynelo_version_id"] = item.VersionId.Trim();
            else
                defaults["cynelo_version_id"] = "1";
            if (!string.IsNullOrWhiteSpace(item.ImageAssetId))
                defaults["cynelo_image_asset_id"] = item.ImageAssetId.Trim();

            var byInstance = workspace.Entities.SingleOrDefault(e => e.Studio?.InstanceKey == instanceKey);
            if (byInstance != null)
            {
                var nextVersion = SameStudioDefaults(byInstance.Studio!, item.Name, defaults)
                    ? byInstance.Studio!.Version
                    : byInstance.Studio!.Version + 1;
                if (nextVersion != byInstance.Studio!.Version)
                    workspace = await memory.SyncStudioAsync(workspace.Id, instanceKey,
                        new(byInstance.Studio.AssetId, nextVersion, item.Name, byInstance.Kind, defaults, byInstance.Id), ct);
                starterIds.Add(byInstance.Id);
                continue;
            }

            var byName = workspace.Entities.FirstOrDefault(e => string.Equals(e.Name, item.Name, StringComparison.OrdinalIgnoreCase));
            if (byName != null)
            {
                if (!string.Equals(byName.Kind, item.Kind, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Reference tag '{item.Name}' already exists in this story as a {byName.Kind}, not a {item.Kind}.");
                if (byName.Studio == null)
                    workspace = await memory.SyncStudioAsync(workspace.Id, instanceKey,
                        new(assetId, 1, item.Name, item.Kind, defaults, byName.Id), ct);
                else
                    workspace = await memory.ChangeStudioLinkAsync(workspace.Id, byName.Id, ScenePromptReducer.Revision(workspace),
                        instanceKey, new(assetId, Math.Max(1, byName.Studio.Version + 1), item.Name, item.Kind, defaults, byName.Id), ct);
                starterIds.Add(byName.Id);
                continue;
            }

            workspace = await memory.SyncStudioAsync(workspace.Id, instanceKey,
                new(assetId, 1, item.Name, item.Kind, defaults), ct);
            var createdEntity = workspace.Entities.SingleOrDefault(e => e.Studio?.InstanceKey == instanceKey)
                ?? workspace.Entities.FirstOrDefault(e => string.Equals(e.Name, item.Name, StringComparison.OrdinalIgnoreCase));
            if (createdEntity != null)
                starterIds.Add(createdEntity.Id);
        }
        state.StarterEntityIds = starterIds.ToList();
        state.ReferencesSeeded = true;
        return workspace;
    }

    private static bool SameStudioDefaults(SceneStudioBinding existing, string displayName, SortedDictionary<string, string> defaults) =>
        existing.DisplayName == displayName &&
        existing.Defaults.Count == defaults.Count &&
        !defaults.Any(p => !existing.Defaults.TryGetValue(p.Key, out var value) || value != p.Value);

    private static string StarterSlug(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        var lastDash = false;
        foreach (var ch in name.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch)) { sb.Append(ch); lastDash = false; }
            else if (!lastDash && sb.Length > 0) { sb.Append('-'); lastDash = true; }
        }
        var slug = sb.ToString().Trim('-');
        if (slug.Length > 48) slug = slug[..48].TrimEnd('-');
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name.Trim().ToLowerInvariant()))).ToLowerInvariant()[..8];
        return string.IsNullOrEmpty(slug) ? hash : $"{slug}-{hash}";
    }

    // Review is a dry run: provisional entity IDs must resolve to the committed identities by name and kind.
    private static ScenePromptExtraction Rebase(ScenePromptExtraction extraction, IReadOnlyList<SceneEntity> planned, SceneWorkspace actual)
    {
        string Id(string id) {
            var proposed = planned.FirstOrDefault(e => e.Id == id);
            return proposed == null ? id : actual.Entities.FirstOrDefault(e => e.Name == proposed.Name && e.Kind == proposed.Kind)?.Id ?? id;
        }
        return extraction with {
            Entities = extraction.Entities.Select(e => e with { Ref = Id(e.Ref) }).ToArray(),
            Changes = extraction.Changes.Select(c => c with {
                Subject = Id(c.Subject), Target = Id(c.Target),
                // The reducer also accepts exact entity references in value for typed relations.
                // Rebase those references too, while preserving ordinary attribute/dialogue text.
                Value = c.Target.Length == 0 && c.Property is ("held_by" or "on" or "in" or "located_at" or
                    "has" or "holds" or "holding" or "carries" or "carrying" or "consumed_by" or "destroyed_by" or "owned_by" or "owns")
                    ? Id(c.Value) : c.Value
            }).ToArray(),
            Events = extraction.Events?.Select(e => e with { Participants = e.Participants.Select(Id).ToArray() }).ToArray()
        };
    }
    private static void ClearPlanRecovery(SceneVideoState state)
    {
        state.PlanRecovery = null;
        state.PlanProblem = null;
        state.PlanCheckpoint = null;
    }

    private async Task<ScenePromptExtraction> InterpretPlanAsync(SceneWorkspace workspace, string prompt, SceneVideoState state, CancellationToken ct)
    {
        var model = state.Model;
        if (state.PlanCheckpoint?.Identity is { } id && id != ScenePromptCheckpoint.Key(workspace, prompt, model))
            state.PlanCheckpoint = null; // New runtime model or scope. Never mix partial results.
        var resumable = interpreter as ISceneShotInterpreter;
        if (resumable != null) state.PlanCheckpoint ??= new();
        using var deadline = new ScenePlanDeadline(options.CurrentValue.PlanCheckTimeoutSeconds,
            resumable?.Limits ?? new(), state.PlanCheckpoint, PlanClock, ct);
        var updates = System.Threading.Channels.Channel.CreateUnbounded<(ScenePromptProgress Progress, bool Renewed)>();
        string? lastStage = null;
        var reporter = new ScenePromptProgressReporter(p => {
            if (p.Stage == "continuity" && lastStage == p.Stage) return;
            lastStage = p.Stage;
            var action = deadline.Observe(p, state.PlanCheckpoint);
            updates.Writer.TryWrite((p, action == ScenePlanDeadline.Action.Renew));
            if (action == ScenePlanDeadline.Action.Checkpoint) throw new ContinuePlanAtCheckpoint();
        });
        var recording = RecordProgressAsync();
        try
        {
            var result = resumable != null
                ? await resumable.InterpretShotAsync(workspace, prompt, model, reporter, state.PlanCheckpoint!,
                    state.PlanRecovery != null && state.PlanProblem?.Code == "preview_timeout", deadline.Token)
                : await interpreter.InterpretAsync(workspace, prompt, model, reporter, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is OperationCanceledException or TimeoutException or HttpRequestException)
        {
            var code = ex switch {
                HttpRequestException http when http.StatusCode == null || (int)http.StatusCode is 408 or 429 or 500 or 502 or 503 or 504 => "model_unavailable",
                HttpRequestException => "model_rejected",
                _ when lastStage == "continuity" => "continuity_timeout",
                _ when lastStage == "waiting" => "queue_timeout",
                _ => "preview_timeout"
            };
            throw new ScenePromptInterpretationException("Shot check interrupted.", model, prompt,
                [new(1, [ScenePromptDiagnostics.Issue(prompt, code, code == "continuity_timeout" ? "continuity" : "$", "No shot was committed.")])]);
        }
        finally { updates.Writer.TryComplete(); await recording; }
        async Task RecordProgressAsync() {
            await foreach (var update in updates.Reader.ReadAllAsync())
                await SceneVideoTrace.PlanningProgressAsync(update.Progress, update.Renewed);
        }
    }
    private static void CommitReviewedClip(
        AgentRun run,
        SceneVideoState state,
        SceneWorkspace virtualWorkspace,
        SceneWorkspace scoped,
        SceneVideoClip previewClip,
        ScenePromptExtraction extraction)
    {
        var storyClipNumber = (virtualWorkspace.Prompts?.Count ?? 0) + 1;
        var preview = new ScenePromptPreview(previewClip.ShotId, ScenePromptReducer.Revision(virtualWorkspace), previewClip.Prompt,
            $"Clip {storyClipNumber}", state.Model, extraction, "Video sequence", previewClip.DurationSeconds);
        SceneVideoMemoryScope.Validate(virtualWorkspace, scoped, preview);
        virtualWorkspace = ScenePromptReducer.Apply(virtualWorkspace, preview);
        previewClip.Preview = preview; ClearPlanRecovery(state);
        var participants = SceneVideoPromptBuilder.Participants(virtualWorkspace, previewClip.ShotId);
        previewClip.PlanDetails = new(participants.Select(e => new ScenePlanEntity(e.Name, e.Kind)).ToArray(),
            participants.Where(e => e.Studio != null).Select(e => new ScenePlanReference(e.Studio!.DisplayName, e.Studio.AssetId,
                Enumerable.Range(1, 3).Select(i => e.Studio.Defaults.GetValueOrDefault($"cynelo_reference_image_{i}")).Where(id => !string.IsNullOrWhiteSpace(id)).Cast<string>().ToArray(),
                e.Studio.Defaults.GetValueOrDefault("cynelo_image_asset_id"))).ToArray());
        state.ReviewWorkspace = virtualWorkspace;
        if (++state.ReviewIndex == state.Clips.Count)
        {
            state.PlannedEntities = virtualWorkspace.Entities; state.ReviewWorkspace = null; run.Phase = "prepare";
            if ((state.Input.ReviewPlan || Dedicated(state)) && !state.PlanReviewed)
                Ask(run, "review", Dedicated(state) ? "Review the shots and exact narration below. One consistent English voice will replace the video’s speech. Approve or describe changes before rendering." : "Review each clip’s action, cast and references. Approve or describe changes before rendering.", [new("approve", "Approve the plan"), new("revise", "Revise the plan")]);
        }
    }

    private static IReadOnlyList<AgentChoice> PlanningChoicesFor(AgentRun run, ScenePlanProblem? problem)
    {
        var isTimeout = problem?.Issues.Any(i => i.Contains("time limit", StringComparison.OrdinalIgnoreCase)) == true;
        var recommendContinue = !isTimeout && problem?.Code == null;
        var continueChoice = new AgentChoice(
            "continue-plan",
            "Continue to video review · keep basic cast links",
            Recommended: recommendContinue ? true : null,
            RecommendationReason: recommendContinue
                ? "The model exhausted its repairs. This keeps named cast links and skips the full scene check."
                : null);
        var retryChoice = new AgentChoice(
            "retry",
            RetryCheckLabel,
            Recommended: !recommendContinue ? true : null,
            RecommendationReason: !recommendContinue
                ? "Resume the full scene check without discarding checked work."
                : null);
        var rest = new AgentChoice[]
        {
            new("reset-plan", "Start this shot’s planning over"),
            new("revise-shot", "Revise this shot’s instructions"),
            new("cancel", "Stop here"),
        };
        return recommendContinue
            ? [continueChoice, retryChoice, .. rest]
            : [retryChoice, continueChoice, .. rest];
    }

    private static IReadOnlyList<AgentChoice> RecoveryChoices(AgentRun run, SceneVideoState state)
    {
        // Always offer Stop — Retry-only recovery is what left sequences waiting for hours.
        if (state.Current < state.Clips.Count && run.Phase is "submit" or "poll")
        {
            var recommendRestart = run.Failures >= 2;
            var retry = new AgentChoice("retry", "Reconnect and retry",
                Recommended: !recommendRestart ? true : null,
                RecommendationReason: !recommendRestart ? "Reconnects to the existing render without starting a duplicate GPU job." : null);
            var restart = new AgentChoice("restart", "Start this clip over · keep completed clips",
                Recommended: recommendRestart ? true : null,
                RecommendationReason: recommendRestart ? "Recommended after repeated recovery failures on this clip." : null);
            return recommendRestart
                ? [restart, retry, new("cancel", "Stop here")]
                : [retry, restart, new("cancel", "Stop here")];
        }

        var clip = state.Current < state.Clips.Count ? state.Clips[state.Current] : null;
        var offerKeepOriginal = run.Phase is "clip-audio-process" or "audio-process";
        var offerSkipTiming = run.Phase == "speech-check" ||
            (run.Phase is not ("project" or "clip-audio-process" or "audio-process") && SceneSpeechTiming.OfferSkip(clip?.Speech));
        var recommendKeepOriginal = offerKeepOriginal && run.Failures >= 2;
        var recommendSkipTiming = !recommendKeepOriginal && offerSkipTiming && run.Failures >= 2;
        var recommendRetry = !recommendKeepOriginal && !recommendSkipTiming;

        var choices = new List<AgentChoice>();
        if (recommendKeepOriginal)
            choices.Add(new("keep-original", "Keep original audio", Recommended: true,
                RecommendationReason: "Recommended after repeated audio processing failures so the sequence can finish."));
        if (recommendSkipTiming)
            choices.Add(new("continue", "Continue without word timing", Recommended: true,
                RecommendationReason: "Recommended after repeated timing failures so the sequence keeps moving."));

        choices.Add(new("retry", "Retry this step",
            Recommended: recommendRetry ? true : null,
            RecommendationReason: recommendRetry ? "Retries this step once while keeping your saved progress." : null));

        if (offerKeepOriginal && !recommendKeepOriginal)
            choices.Add(new("keep-original", "Keep original audio"));
        if (offerSkipTiming && !recommendSkipTiming)
            choices.Add(new("continue", "Continue without word timing"));
        if (clip != null && state.SpeechReviewEnabled && clip.SpeechRetries < 2 &&
            run.Phase is "speech-check" or "clip-audio-process" or "clip-audio-plan" or "clip-audio-check")
            choices.Add(new("regenerate", "Regenerate this clip"));
        choices.Add(new("cancel", "Stop here"));
        return choices;
    }

    private static void ResetRender(SceneVideoClip clip)
    {
        // Selecting an earlier attempt must never recycle another render's idempotency key.
        if (clip.Takes.Count > 0)
            clip.RenderAttempt = Math.Max(clip.RenderAttempt, clip.Takes.Max(t => t.Attempt) + 1);
        clip.CrewBrief.Clear(); clip.Scan = null; clip.RecommendedAttempt = null;
        clip.VisualCues = null; clip.TimelineCues = null;
        clip.VisualRechecks = clip.SpeechRechecks = 0;
        clip.EndingRechecked = false;
        clip.TimelinePrepared = false;
        clip.Boundary = null;
        clip.AudioPreview = null; clip.AudioPreviewReview = null; clip.ApprovedAudioVersion = null;
        clip.KeepOriginalAudio = false;
        clip.StripOriginalVocals = false; clip.MuteAllAudio = false; clip.RemoveBackgroundAudio = false; clip.SpeechDiagnosis = null;
        clip.SubmittedAt = null; clip.LastQueuedAt = null; clip.WaitExtendedAt = null; clip.FinalizingSinceAt = null; clip.ProviderJobId = null;
        clip.LastCheckedAt = null; clip.LastCheckSucceeded = null; clip.RendererStatus = null;
        clip.Progress = null;
    }
    private static SceneRenderProgress? NormalizeProgress(SceneRenderJob job) => job.Status == "completed"
        ? new(100, "Completed", "Video saved and ready.", job.Progress?.UpdatedAt, false)
        : job.Progress is { } progress ? progress with {
            Percent = progress.Percent is >= 0 ? Math.Min(progress.Percent.Value, 99) : null,
            Stage = (progress.Stage ?? "Rendering").Truncate(100), Detail = progress.Detail?.Truncate(500), Estimated = true
        } : null;
    private static string ProgressSummary(SceneVideoClip clip) => clip.Progress is { Percent: { } percent } progress
        ? $" Estimated progress: {percent}% — {progress.Stage}." : "";
    private static void Ask(AgentRun run, string kind, string prompt, IReadOnlyList<AgentChoice> choices, string? code = null)
    { run.Status = "waiting"; run.Reply = null; run.Question = new(Guid.NewGuid().ToString("N"), kind, prompt, choices, Code: code); }
}

internal static class WorkflowText
{
    public static string Truncate(this string value, int length) => value.Length <= length ? value : value[..length];
    public static string TakeLastText(this string value, int length) => value.Length <= length ? value : value[^length..];
}
