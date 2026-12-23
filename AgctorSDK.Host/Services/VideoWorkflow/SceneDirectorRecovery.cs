namespace AgctorSDK.Host.Services.VideoWorkflow;

public sealed record SceneDirectorDecision(DateTimeOffset At, int? ClipIndex, string Phase, string Action,
    string Reason, string Outcome, string Source);

// Advice is a capability selected from the current evidence, never a prompt, a tool call or an approval.
public sealed record SceneDirectorProposal(string RenderKey, string? JobId, string Revision, string? Choice);

internal static class SceneDirectorRecovery
{
    // Keep the latest decisions in the same transaction as the action. Never include model text or exception bodies.
    public static void Record(SceneVideoState state, string phase, string action, string reason, string outcome,
        string source = "Director", int? index = null)
    {
        // Manual review also needs a record of decisions affecting the cut.
        if (!SceneDirectorPolicy.Active(state) && phase is not ("ending-recheck" or "retake-framing" or "retake-recovery" or "anatomy")) return;
        int? slot = index is >= 0 && index < state.Clips.Count ? SceneDirectorPolicy.FirstSlot(state) + index : null;
        var history = state.DirectorDecisions;
        history.Add(new(DateTimeOffset.UtcNow, slot, phase, action, reason, outcome, source));
        if (history.Count > 96) history.RemoveRange(0, history.Count - 96);
    }

    public static bool CanDirect(SceneVideoState state) =>
        SceneDirectorPolicy.Active(state) && !state.Input.ReviewPlan && state.Input.ReviewTakes != true &&
        state.Retake == null && !state.ResolvingSavedRetake;

    public static FilmTake? CurrentTake(SceneVideoClip clip) =>
        clip.Takes.LastOrDefault(t => t.Attempt == clip.RenderAttempt && t.JobId == clip.ProviderJobId);

    public static bool FailedVisibilityRequest(SceneVideoState state, SceneVideoClip clip) =>
        state.Retake?.ShotId == clip.ShotId && clip.RetakeInstruction is { Length: > 0 } note &&
        clip.Continuity?.CreatorCheck?.Status == "concerns" && SceneBoundaryGuidance.RequiresVisibleEnding(note);

    private static bool MayCorrectReplacement(SceneVideoState state, SceneVideoClip clip) =>
        state.ProductionEnabled && state.Input is { DirectorMode: true, AllowDirectorRetake: true, FilmQuality: true,
            ReviewPlan: false, ReviewTakes: not true, RetakeId: not null, KeepLaterClips: true } &&
        !state.ResolvingSavedRetake && state.Clips.Count == 1 && state.Retake?.ShotId == clip.ShotId &&
        state.Input.RetakeInstruction == clip.RetakeInstruction && !string.IsNullOrWhiteSpace(clip.RetakeInstruction);

    public static bool CanSelectCurrent(SceneVideoState state, SceneVideoClip clip) =>
        (CanDirect(state) || MayCorrectReplacement(state, clip) && clip.Continuity?.CreatorCheck?.Status == "passed") &&
        clip.DirectorRetakeAttempt == clip.RenderAttempt &&
        clip.RecommendedAttempt == clip.RenderAttempt && CurrentTake(clip) is { } take &&
        SceneFilmQuality.Recommend([take]) == clip.RenderAttempt;

    // Only evidence-backed corrections are offered. The model cannot invent its own action,
    // overwrite an approved line, spend a second attempt or turn a signal peak into a defect.
    public static IReadOnlyList<string> Options(SceneVideoState state, SceneVideoClip clip)
    {
        var replacement = MayCorrectReplacement(state, clip) && FailedVisibilityRequest(state, clip);
        if ((!CanDirect(state) && !replacement) || clip.VisualAccepted || clip.Accepted ||
            clip.Continuity == null || clip.AudioReviewRequired || clip.AudioDecision != null ||
            clip.ApprovedAudioVersion != null || clip.KeepOriginalAudio || clip.MuteAllAudio ||
            clip.StripOriginalVocals || clip.RemoveBackgroundAudio || clip.PendingTake != null)
            return [];

        var take = CurrentTake(clip);
        if (!replacement && clip.Continuity.Status == "uncertain" && clip.VisualRechecks == 0 && take?.SyncNote == null)
            return ["recheck", "escalate"];

        if (state.Input.AllowDirectorRetake != true || state.Input.FilmQuality != true ||
            state.Input.NarrationMode == "dedicated" || state.SilenceAllAudio ||
            clip.DirectorRetakeAttempt != null || clip.VisualRetries != 0 || clip.SpeechRetries != 0 ||
            clip.RenderAttempt >= Math.Clamp(state.MaxAttempts, 1, 5) ||
            state.SpeechReviewEnabled && (!clip.SpeechAccepted || clip.SpeechVerified != true) ||
            clip.Continuity.Status != "concerns" || clip.Continuity.TransitionStatus == "uncertain" ||
            take is not { Status: "concerns", Frames: > 0, Signals.Count: 0, SyncNote: null } ||
            clip.Takes.Count != 1 || string.IsNullOrWhiteSpace(take.JobId) ||
            take.VideoUrl != clip.VideoUrl || !HttpSceneVideoRenderer.ValidArtifactUrl(clip.VideoUrl) ||
            !SceneFilmQuality.Axes.All(axis => take.Findings.TryGetValue(axis, out var finding) &&
                SceneFilmQuality.Valid(axis, finding, clip.DurationSeconds)))
            return [];

        // A limb can be unjudgeable because the camera pulled too far back.
        // Allow reframing only with independent, time-localized evidence.
        // This never turns an uncertain anatomy verdict into a passing one.
        bool LateFailure(string axis) => take.Findings[axis] is { Status: "concerns", At: double at } &&
            at >= clip.DurationSeconds * .70;
        var lostFraming = replacement && LateFailure("photography") &&
            take.Findings["motion"] is { Status: "concerns", At: not null } &&
            SceneRetakeComposition.NeedsBothHands(clip.RetakeInstruction!);
        if (SceneFilmQuality.Axes.Any(axis => take.Findings[axis].Status == "uncertain" &&
                !(lostFraming && axis == "anatomy" && take.Findings[axis].At != null))) return [];
        if (replacement)
            return take.RetakeInstruction == clip.RetakeInstruction &&
                (LateFailure("motion") || clip.ProtectForeground && LateFailure("photography"))
                ? ["protect-ending"] : [];
        var options = SceneFilmQuality.Axes.Where(axis => take.Findings[axis].Status == "concerns").ToList();
        if (clip.Continuity.TransitionStatus == "concerns") options.Add("continuity");
        if (options.Count == 0) return [];
        options.Add("escalate");
        return options;
    }

    // Only locally authored, bounded directions enter the next request. Keep the original Scene Memory prompt.
    public static string Correction(string axis) => axis switch
    {
        "motion" => "Keep contact, weight and motion physically consistent. Show a clear path around obstacles.",
        "identity" => "Keep the same subject, facial proportions, wardrobe and props as in the approved references.",
        "anatomy" => "Restore the affected character's established anatomy and limb attachments. Keep the free limb distinct through the camera move. Preserve all other action, contacts, composition and lighting.",
        "photography" => "Keep the scripted subject in sharp focus with stable framing and motivated camera movement.",
        "performance" => "Match the intended emotion, gaze and timing of each scripted reaction.",
        "design" => "Preserve the approved layout, object positions, materials and scale throughout the shot.",
        "color" => "Keep lighting, exposure and white balance consistent across the cut unless the script changes them.",
        "editing" => "Avoid accidental jump cuts, frozen holds and repeated beats. Preserve the intended edit.",
        "audience" => "Make the scripted action legible and show its result before the cut.",
        "continuity" => "Match the adjacent frames, screen direction and action at both edges of this shot.",
        _ => throw new ArgumentOutOfRangeException(nameof(axis))
    };

    public static string Finding(SceneVideoClip clip)
    {
        var take = CurrentTake(clip);
        if (take?.SyncNote != null) return "Visible speech and word timing may be out of sync.";
        if (take?.Signals.Count > 0) return "The motion scan flagged a possible cut, pause or flash.";
        if (take?.Frames == 0) return "The full motion scan was unavailable.";
        if (take != null)
        {
            var axes = SceneFilmQuality.Axes.Where(a => take.Findings.GetValueOrDefault(a)?.Status is "concerns" or "uncertain");
            var names = string.Join(", ", axes);
            if (names.Length > 0) return $"The crew flagged {names} on take {clip.RenderAttempt}.";
        }
        return clip.Continuity?.TransitionStatus is "uncertain" or "concerns"
            ? "The transition between shots could not be verified."
            : $"Visual continuity is unresolved on take {clip.RenderAttempt}.";
    }
}
