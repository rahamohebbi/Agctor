using System.Text.Json;
using AgctorSDK.Host.Services.VideoWorkflow;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class SceneDirectorProgressTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(1);
    private static SceneVideoState Rendering() => new()
    {
        ProductionEnabled = true,
        Input = new("test", null, "A harbour.", DirectorMode: true),
        Clips = [new() { ProviderJobId = "job", SubmittedAt = Now.AddHours(-1), LastCheckSucceeded = true }]
    };

    [Theory]
    [InlineData("Preparing video", null, "Generating video", 10, true)]
    [InlineData("Generating video", 42, "Generating video", 43, true)]
    [InlineData("Generating video", 68, "Processing video", null, true)]
    [InlineData("Processing video", 92, "Processing video", 96, false)]
    [InlineData("Saving video", 97, "Saving video", 98, false)]
    [InlineData("Processing video", null, "Saving video", null, true)]
    [InlineData("Generating video", 42, "Generating video", 42, false)]
    [InlineData("Generating video", 42, "Generating video", 41, false)]
    [InlineData("Generating video", 70, "Generating video", 78, false)]
    [InlineData("Processing video", null, "Processing video", null, false)]
    [InlineData("Saving video", 97, "Processing video", 98, false)]
    [InlineData("Queued", null, "Preparing video", null, false)]
    [InlineData("Generating video", 30, "Status unavailable", 31, false)]
    [InlineData("Checking status", null, "Generating video", 40, false)]
    [InlineData("Processing video", 99, "Saving video", 100, false)]
    public void Only_credible_milestones_extend_the_same_job_once(string from, int? before, string to, int? after, bool expected)
    {
        var state = Rendering();
        var prior = new SceneRenderProgress(before, from, null, Now.AddSeconds(-10));
        var job = new SceneRenderJob("job", "running", Progress: new(after, to, null, Now));
        Assert.Equal(expected, SceneDirectorProgress.TryExtend(state, job, prior, Now));
        Assert.Equal(expected ? Now : (DateTimeOffset?)null, state.Clips[0].WaitExtendedAt);
        if (expected)
        {
            var resumed = JsonSerializer.Deserialize<SceneVideoState>(JsonSerializer.Serialize(state))!;
            Assert.False(SceneDirectorProgress.TryExtend(resumed, job, prior, Now.AddSeconds(1)));
            Assert.Equal(Now, resumed.Clips[0].WaitExtendedAt);
        }
    }

    [Fact]
    public void Manual_runs_retakes_stale_reports_and_unverified_jobs_keep_the_timeout()
    {
        var state = Rendering();
        var prior = new SceneRenderProgress(30, "Generating video", null, Now.AddMinutes(-5));
        var current = prior with { Percent = 32, UpdatedAt = Now };
        var job = new SceneRenderJob("job", "running", Progress: current);
        bool Extend(SceneRenderJob? report = null) => SceneDirectorProgress.TryExtend(state, report ?? job, prior, Now);

        Assert.False(Extend(job with { Id = "replacement" }));
        Assert.False(Extend(job with { Status = "queued" }));
        Assert.False(Extend(job with { Status = "failed" }));
        Assert.False(Extend(job with { Progress = null }));
        Assert.False(Extend(job with { Progress = current with { UpdatedAt = Now.AddMinutes(-3) } }));
        Assert.False(Extend(job with { Progress = current with { UpdatedAt = Now.AddSeconds(1) } }));
        Assert.False(Extend(job with { Progress = current with { UpdatedAt = null } }));
        Assert.False(SceneDirectorProgress.TryExtend(state, job, null, Now));
        Assert.False(SceneDirectorProgress.TryExtend(state, job, prior with { UpdatedAt = Now }, Now));
        state.Clips[0].LastCheckSucceeded = false;
        Assert.False(Extend());
        state.Clips[0].LastCheckSucceeded = true;
        state.Input = state.Input with { DirectorMode = false };
        Assert.False(Extend());
        state.Input = state.Input with { DirectorMode = true, RetakeId = "saved" };
        Assert.False(Extend());
        Assert.Null(state.Clips[0].WaitExtendedAt);
    }
}

public sealed partial class SceneVideoWorkflowTests
{
    [Fact]
    public async Task Director_extends_a_progressing_render_once_without_resubmitting()
    {
        var run = await WaitingRun(clips: 1, waiting: false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.ProductionEnabled = true;
        state.Input = state.Input with { DirectorMode = true };
        state.Clips[0].Progress = new(40, "Generating video", null, DateTimeOffset.UtcNow.AddSeconds(-20));
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "running", "First deadline");

        renderer.PollStatus = "running";
        renderer.PollProgress = new(50, "Generating video", null, DateTimeOffset.UtcNow.AddSeconds(-5));
        MakeDue(run.Id);
        run = await Tick(run.Id);
        Assert.Equal("running", run.Status);
        Assert.Equal("poll", run.Phase);
        Assert.NotNull(SceneVideoLoop.State(run).Clips[0].WaitExtendedAt);

        MakeDue(run.Id);
        lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        state = SceneVideoLoop.State(lease.Run);
        state.Clips[0].WaitExtendedAt = DateTimeOffset.UtcNow.AddMinutes(-50);
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "running", "Second deadline");
        renderer.PollProgress = new(60, "Generating video", null, DateTimeOffset.UtcNow);
        MakeDue(run.Id);
        run = await Tick(run.Id);
        Assert.Equal("timeout", run.Question?.Kind);
        Assert.Empty(renderer.Requests);
        Assert.Equal(2, renderer.CheckCount);
    }
}
