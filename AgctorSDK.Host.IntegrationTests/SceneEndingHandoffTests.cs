using System.Text.Json;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.VideoWorkflow;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed partial class SceneVideoWorkflowTests
{
    [Fact]
    public async Task Six_clip_handoff_keeps_manual_reviews_but_does_not_repeat_them_when_vision_times_out()
    {
        var run = await ProductionRun();
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.Input = state.Input with { DirectorMode = false, FilmQuality = true, TotalSeconds = 60, ClipSeconds = 10 };
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Six shots");
        critic.TimedOut = true;
        production.Scan = new(240, 10, []);
        int approvals = 0, reviews = 0;
        for (int step = 0; step < 200 && !run.IsTerminal; step++)
        {
            // Each tick reopens SQLite. Recover some endings and lose the model on the others.
            critic.EndingTimedOut = reviews is 3 or 4;
            run = await ActorTick(run.Id);
            if (run.Question == null) continue;
            if (run.Question.Kind == "review")
            {
                Assert.Empty(renderer.Requests);
                approvals++;
                await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
                continue;
            }
            Assert.Equal("continuity", run.Question.Kind);
            Assert.Equal(++reviews, renderer.Requests.Count);
            await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "accept", null));
        }
        Assert.Equal("completed", run.Status);
        Assert.Equal(1, approvals);
        Assert.Equal(6, reviews);
        Assert.Equal(6, critic.Calls);
        Assert.Equal(5, critic.EndingCalls);
        Assert.Equal(6, renderer.Requests.Count);
        state = SceneVideoLoop.State(run);
        for (int i = 1; i < 6; i++)
        {
            var previous = state.Clips[i - 1];
            Assert.Equal(previous.LastFrameUrl, renderer.Requests[i].FirstFrameUrl);
            Assert.Equal($"{run.Id}-{i}-1", renderer.Requests[i].PreviousJobKey);
            Assert.True(previous.Accepted);
            Assert.Equal("uncertain", previous.Continuity!.Status);
            if (i is 3 or 4)
            {
                Assert.Null(previous.Boundary);
                Assert.Empty(await memory.ReadBoundariesAsync(run.WorkspaceId, previous.ShotId, $"{run.Id}-{i}-1"));
                Assert.Contains("unverified", renderer.Requests[i].BoundaryInstruction);
                Assert.Contains(state.DirectorDecisions, d => d.ClipIndex == i && d.Outcome.Contains("unverified"));
            }
            else Assert.Contains("OBSERVED MOVEMENT", renderer.Requests[i].BoundaryInstruction);
        }
    }

    private async Task<AgentRun> AwaitEndingCheck()
    {
        var run = await ProductionRun(false);
        critic.TimedOut = critic.EndingTimedOut = true;
        for (var i = 0; i < 20 && run.Question == null; i++) run = await ActorTick(run.Id);
        Assert.Equal("continuity", run.Question?.Kind);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "accept", null));
        run = await ActorTick(run.Id);
        run = await ActorTick(run.Id);
        Assert.Equal("ending-recheck", run.Phase);
        return run;
    }

    [Theory]
    [InlineData("missing-frame")]
    [InlineData("retired-take")]
    [InlineData("unaccepted")]
    [InlineData("mixed-motion")]
    public async Task Ending_timeout_does_not_authorize_an_unsafe_handoff(string issue)
    {
        var run = await AwaitEndingCheck();
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        var clip = state.Clips[0];
        if (issue == "missing-frame") clip.LastFrameUrl = null;
        if (issue == "retired-take") clip.Takes.Add(new(1, "other", "passed", 10, "", new(), [],
            clip.VideoUrl, clip.LastFrameUrl, clip.VideoPrompt, null, null));
        if (issue == "unaccepted") clip.Accepted = false;
        if (issue == "mixed-motion") production.EndingMotion = new(.4, "mixed", false);
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Check");
        run = await ActorTick(run.Id);
        Assert.Equal("boundary", run.Question?.Kind);
        Assert.False(SceneVideoLoop.State(run).Clips[1].BoundaryBypass);
        Assert.Single(renderer.Requests);
    }

    [Fact]
    public async Task Recheck_from_a_paused_boundary_does_not_trigger_another_full_review()
    {
        var run = await AwaitEndingCheck();
        production.EndingMotion = new(.4, "mixed", false);
        run = await ActorTick(run.Id);
        Assert.Equal("boundary", run.Question?.Kind);
        production.EndingMotion = null;
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "recheck", null));
        run = await ActorTick(run.Id);
        Assert.Null(run.Question);
        Assert.Contains("unverified", run.Summary);
        run = await ActorTick(run.Id);
        Assert.Equal("commit", run.Phase);
        Assert.Equal(1, critic.EndingCalls);
        Assert.Equal(1, critic.Calls);
        Assert.Single(renderer.Requests);
    }
}
