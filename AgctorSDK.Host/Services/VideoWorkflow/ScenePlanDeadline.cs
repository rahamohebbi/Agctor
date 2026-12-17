namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>
/// Only new validated work buys more time. The actor still needs a minute to save
/// the run before its ten-minute mailbox expires. Measure elapsed time monotonically.
/// </summary>
internal sealed class ScenePlanDeadline : IDisposable
{
    private readonly TimeProvider clock;
    private readonly long start;
    private readonly TimeSpan window;
    private readonly TimeSpan ceiling;
    private readonly TimeSpan reserve;
    private readonly CancellationTokenSource timer;
    private readonly CancellationTokenSource linked;
    private long milestone;
    private TimeSpan expires;

    internal static (double Window, double Ceiling, double Call) Budgets(double seconds, ScenePromptRuntimeOptions limits)
    {
        var ceiling = Math.Clamp(double.IsFinite(limits.TotalTimeoutSeconds) ? limits.TotalTimeoutSeconds : 900, 1, 540);
        var call = Math.Clamp(double.IsFinite(limits.CallTimeoutSeconds) ? limits.CallTimeoutSeconds : 180, .05, 600);
        return (Math.Clamp(double.IsFinite(seconds) ? seconds : 420, .05, ceiling), ceiling, call);
    }

    internal ScenePlanDeadline(double seconds, ScenePromptRuntimeOptions limits, ScenePromptCheckpoint? saved,
        TimeProvider clock, CancellationToken cancellation)
    {
        this.clock = clock;
        start = clock.GetTimestamp();
        var budgets = Budgets(seconds, limits);
        ceiling = TimeSpan.FromSeconds(budgets.Ceiling);
        window = TimeSpan.FromSeconds(budgets.Window);
        // Leave room for one more inference and a short queue wait. A small custom
        // budget must still allow work in the first half of a turn.
        reserve = TimeSpan.FromSeconds(Math.Min(ceiling.TotalSeconds / 2, budgets.Call + 15));
        milestone = Position(saved);
        expires = window;
        timer = new CancellationTokenSource(window, clock);
        linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timer.Token);
    }

    internal CancellationToken Token => linked.Token;

    // First-pass extraction and the subsequent completeness check are distinct
    // milestones. Resuming the same checkpoint or splitting a section earns no time.
    internal static long Position(ScenePromptCheckpoint? saved) =>
        saved == null ? 0 : 2L * saved.NextPart + (saved.PendingCoverage == null ? 0 : 1);

    internal enum Action { None, Renew, Checkpoint }

    internal Action Observe(ScenePromptProgress progress, ScenePromptCheckpoint? saved)
    {
        Token.ThrowIfCancellationRequested();
        var elapsed = clock.GetElapsedTime(start);
        if (elapsed >= expires)
        {
            timer.Cancel();
            Token.ThrowIfCancellationRequested();
        }
        if (progress.Part <= 0 || progress.Part > progress.TotalParts) return Action.None;
        var position = progress.Stage switch
        {
            "extraction_checked" when progress.CompletedParts == progress.Part - 1 => 2L * progress.Part - 1,
            "section_complete" when progress.CompletedParts == progress.Part => 2L * progress.Part,
            _ => 0
        };
        if (position <= milestone || (saved != null && Position(saved) != position)) return Action.None;
        milestone = position;
        if (saved != null && ceiling - elapsed <= reserve) return Action.Checkpoint;

        var next = elapsed + window < ceiling ? elapsed + window : ceiling;
        if (next <= expires) return Action.None;
        expires = next;
        timer.CancelAfter(expires - elapsed);
        return Action.Renew;
    }

    public void Dispose()
    {
        linked.Dispose();
        timer.Dispose();
    }
}
