using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.VideoWorkflow;
using Moq;
using Decision = AgctorSDK.Host.Services.VideoWorkflow.ScenePlanDeadline.Action;

namespace AgctorSDK.Host.IntegrationTests;

public sealed partial class SceneVideoWorkflowTests
{
    // A single one-shot timer is active per shot. Model requests finish immediately
    // in real time and advance the planner clock by their recorded durations.
    private sealed class ShotClock : TimeProvider
    {
        private TimeSpan now;
        private Timer? timer;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => now.Ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }
        public void Advance(double seconds)
        {
            now += TimeSpan.FromSeconds(seconds);
            timer?.FireIfDue();
        }
        private sealed class Timer(ShotClock clock, TimerCallback callback, object? state) : ITimer
        {
            private TimeSpan? due;
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                return true;
            }
            public void FireIfDue()
            {
                if (due is null || clock.now < due) return;
                due = null;
                callback(state);
            }
            public void Dispose() => due = null;
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }

    [Fact]
    public void AdaptiveDeadline_validated_work_extends_the_initial_window_but_cannot_overrun_the_actor()
    {
        var clock = new ShotClock();
        using var deadline = new ScenePlanDeadline(420, new(), null, clock, default);
        clock.Advance(310);
        Assert.Equal(Decision.Renew, deadline.Observe(new("section_complete", 1, 2, 1, ""), null));
        clock.Advance(111);
        Assert.False(deadline.Token.IsCancellationRequested);
        clock.Advance(119);
        Assert.True(deadline.Token.IsCancellationRequested);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            deadline.Observe(new("section_complete", 2, 2, 2, ""), null));
    }

    [Fact]
    public void AdaptiveDeadline_only_new_milestones_renew_the_clock()
    {
        var clock = new ShotClock();
        var saved = new ScenePromptCheckpoint { NextPart = 1 };
        using var deadline = new ScenePlanDeadline(40, new(), saved, clock, default);
        clock.Advance(31);
        Assert.Equal(Decision.None, deadline.Observe(new("section_complete", 1, 3, 1, ""), saved));
        Assert.Equal(Decision.None, deadline.Observe(new("section_complete", 2, 3, 2, ""), saved));
        saved.PendingCoverage = new([], [], []);
        Assert.Equal(Decision.Renew, deadline.Observe(new("extraction_checked", 2, 3, 1, ""), saved));
        clock.Advance(32);
        Assert.False(deadline.Token.IsCancellationRequested);
        Assert.Equal(Decision.None, deadline.Observe(new("extraction_checked", 2, 3, 1, ""), saved));
        foreach (var stage in new[] { "waiting", "resuming", "splitting", "reviewing", "interpreting",
            "repairing", "continuity", "validating", "unknown" })
            Assert.Equal(Decision.None, deadline.Observe(new(stage, 3, 3, 3, ""), saved));
        clock.Advance(8);
        Assert.True(deadline.Token.IsCancellationRequested);
    }

    [Fact]
    public void AdaptiveDeadline_short_preview_limits_and_external_cancellation_still_win()
    {
        var clock = new ShotClock();
        using var capped = new ScenePlanDeadline(420, new() { TotalTimeoutSeconds = 30 }, null, clock, default);
        clock.Advance(30);
        Assert.True(capped.Token.IsCancellationRequested);
        using var stop = new CancellationTokenSource();
        using var renewed = new ScenePlanDeadline(420, new(), null, clock, stop.Token);
        clock.Advance(20);
        Assert.Equal(Decision.Renew, renewed.Observe(new("section_complete", 1, 2, 1, ""), null));
        stop.Cancel();
        Assert.True(renewed.Token.IsCancellationRequested);
    }

    [Theory]
    [InlineData(4, 8)] // Four sections checked after 362s. All five had taken 418s.
    [InlineData(5, 7)] // Fourth first pass at 358s. Four sections had taken 382s.
    [InlineData(6, 5)] // A renewed window allows the third first pass to finish at 424s.
    [InlineData(8, 7)] // Clip 5 at 16:08. Save the first pass at 397s before coverage.
    [InlineData(7, 10)] // Only continuity remains at the handoff.
    public async Task AdaptiveDeadline_continues_long_shots_without_replaying_checked_work(int scenario, int handoff)
    {
        var clock = new ShotClock();
        // Reproduce the elapsed section times of clips 4 and 5, then simulate
        // the unfinished work. No requests leave the test process.
        double[] durations = scenario switch
        {
            4 => [179, 19, 17, 14, 46, 19, 49, 19, 44, 12, 104],
            5 => [71, 19, 74, 18, 75, 20, 81, 24, 78, 25, 91],
            6 => [125, 41, 100, 46, 112, 30, 67, 14, 45, 18, 81],
            8 => [109, 19, 74, 18, 76, 20, 81, 25, 73, 21, 75],
            _ => [50, 20, 50, 20, 50, 20, 50, 20, 60, 20, 150]
        };
        int calls = 0;
        var client = new Mock<IHttpClientFactory>();
        client.Setup(f => f.CreateClient(OllamaScenePromptInterpreter.ClientName)).Returns(() =>
            new HttpClient(new StubHandler(_ =>
            {
                clock.Advance(durations[calls++]);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = new {
                    content = """{"entities":[],"changes":[],"events":[],"questions":[],"factReviews":{}}""" } }) };
            })));
        var run = await ProductionRun();
        run = await ActorTick(run.Id);
        run = await ActorTick(run.Id);
        Assert.Equal("plan-review", run.Phase);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.Clips[0].Prompt = string.Join(" ", "abcde".Select(c => new string(c, 300) + "."));
        state.MaxAttempts = 1; // No automatic retries available. A handoff still makes progress.
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Ready");
        using (var first = new OllamaScenePromptInterpreter(client.Object))
            run = await ActorTick(run.Id, sceneInterpreter: first, clock: clock);
        state = SceneVideoLoop.State(run);
        Assert.Equal("running", run.Status);
        Assert.Equal("plan-review", run.Phase);
        Assert.Equal(0, run.Failures);
        Assert.Null(run.Question);
        Assert.Null(state.PlanRecovery);
        Assert.Null(state.PlanProblem);
        Assert.Equal(0, state.ReviewIndex);
        Assert.Null(state.Clips[0].Preview);
        Assert.NotNull(state.PlanCheckpoint);
        Assert.Equal(handoff, calls);
        Assert.Equal(handoff / 2, state.PlanCheckpoint.NextPart);
        Assert.Equal(handoff % 2 == 1, state.PlanCheckpoint.PendingCoverage != null);
        Assert.Contains("Continuing automatically", run.Summary);
        Assert.Empty(renderer.Requests);
        using (var second = new OllamaScenePromptInterpreter(client.Object))
            run = await ActorTick(run.Id, sceneInterpreter: second, clock: clock);
        state = SceneVideoLoop.State(run);
        Assert.Equal(11, calls);
        Assert.Equal(1, state.ReviewIndex);
        Assert.NotNull(state.Clips[0].Preview);
        Assert.Null(state.PlanCheckpoint);
        Assert.Null(state.PlanProblem);
        Assert.Null(run.Question);
        var events = await runs.EventsAsync(run.Id);
        Assert.Contains(events, e => e.Message.Contains("Scene check time extended"));
        Assert.Contains(events, e => e.Route?.Brief?.Contains("Section 4/5 · Check for missing") == true);
        Assert.Contains(events, e => e.Route?.Brief?.Contains("checked · 1/") == true);
        run = await ActorTick(run.Id);
        Assert.Equal("review", run.Question?.Kind);
        Assert.Empty(renderer.Requests);
    }
}
