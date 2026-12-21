namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>At a deadline, allow one more wait for a verified job that is advancing.</summary>
internal static class SceneDirectorProgress
{
    public static bool TryExtend(SceneVideoState state, SceneRenderJob job, SceneRenderProgress? prior, DateTimeOffset now)
    {
        if (!SceneDirectorPolicy.Active(state) || state.Input.ReviewPlan || state.Retake != null ||
            state.ResolvingSavedRetake || job.Status != "running" || string.IsNullOrWhiteSpace(job.Id) ||
            prior?.UpdatedAt is not { } previous || job.Progress is not { UpdatedAt: { } updated } current ||
            updated <= previous || updated > now || now - updated > TimeSpan.FromMinutes(2)) return false;

        var clip = state.Clips[state.Current];
        if (clip.WaitExtendedAt != null || clip.ProviderJobId != job.Id || clip.LastCheckSucceeded != true ||
            clip.SubmittedAt is not { } submitted || updated < submitted) return false;

        // Cynelo's GenerationProgress maps sampler steps to 8–68%. Beyond that, an
        // encode heartbeat can increase the estimate even if the GPU is stalled.
        if (current.Stage == "Generating video" && current.Estimated && current.Percent is not (> 8 and <= 68))
            return false;
        if (current.Percent is < 0 or > 99 || prior.Percent is < 0 or > 99 || current.Percent < prior.Percent)
            return false;

        var from = Stage(prior.Stage);
        var to = Stage(current.Stage);
        if (from == 0 || to < 2 || to < from) return false;
        if (to == from && (current.Estimated && current.Stage != "Generating video" ||
            !(current.Percent > prior.Percent))) return false;

        clip.WaitExtendedAt = now;
        return true;
    }

    // Queued and preparing are valid starting points. Unknown status and heartbeats
    // alone are never evidence that a render advanced.
    private static int Stage(string stage) => stage switch
    {
        "Queued" or "Preparing video" => 1,
        "Generating video" => 2,
        "Processing video" => 3,
        "Saving video" => 4,
        _ => 0
    };
}
