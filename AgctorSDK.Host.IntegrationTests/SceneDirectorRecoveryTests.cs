using System.Text.Json;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.VideoWorkflow;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed partial class SceneVideoWorkflowTests
{
    private sealed class Advice(string? choice) : ISceneDirectorAdvisor
    {
        public int Calls;
        public IReadOnlyList<string>? Options;
        public Task<string?> RecommendAsync(SceneVideoState state, IReadOnlyList<string> options, CancellationToken ct)
        {
            Calls++;
            Options = options;
            return Task.FromResult(choice);
        }
    }

    private async Task<AgentRun> CrewRun(bool allow = true, bool manual = false, int maxAttempts = 3)
    {
        var run = await DirectorRun();
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.Input = state.Input with { FilmQuality = true, AllowDirectorRetake = allow, ReviewTakes = manual };
        state.MaxAttempts = maxAttempts;
        production.Scan = new(360, 15, []);
        critic.Findings = SceneFilmQuality.Axes.ToDictionary(a => a, _ => new FilmFinding("passed", "Clear"));
        critic.Findings["motion"] = new("concerns", "private model detail", 3);
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Crew ready");
        return (await runs.GetAsync(run.Id))!;
    }

    private async Task<AgentRun> UntilDirector(AgentRun run, Advice advice, Func<AgentRun, bool> finished)
    {
        for (var step = 0; step < 64 && run.Status != "waiting" && !run.IsTerminal && !finished(run); step++)
        {
            MakeDue(run.Id);
            run = await ActorTick(run.Id, advisor: advice);
        }
        return run;
    }

    [Fact]
    public async Task Director_targets_anatomy_without_rewriting_the_action()
    {
        var run = await CrewRun();
        critic.Findings!["motion"] = new("passed", "Clear");
        critic.Findings["anatomy"] = new("concerns", "Left hand merges into torso.", 5);
        var advice = new Advice("anatomy");
        run = await UntilDirector(run, advice, _ => renderer.Requests.Count == 2);
        Assert.Equal(new[] { "anatomy", "escalate" }, advice.Options);
        Assert.Equal(2, renderer.Requests.Count);
        Assert.Equal(renderer.Requests[0].Prompt, renderer.Requests[1].Prompt);
        Assert.Contains("established anatomy", renderer.Requests[1].BoundaryInstruction);
    }

    [Fact]
    public async Task Director_rechecks_a_corrective_take_after_restart_and_keeps_the_original_script()
    {
        var run = await CrewRun();
        var advice = new Advice("motion");
        run = await UntilDirector(run, advice, r => SceneVideoLoop.State(r).Clips.FirstOrDefault()?.DirectorRetakeAttempt != null);
        Assert.Equal("submit", run.Phase);
        Assert.Single(renderer.Requests);
        Assert.Equal(new[] { "motion", "escalate" }, advice.Options);
        var first = SceneVideoLoop.State(run).Clips[0];
        Assert.Equal(2, first.DirectorRetakeAttempt);
        Assert.Equal(1, Assert.Single(first.Takes).Attempt);
        Assert.Null(first.Speech); Assert.Null(first.Boundary); Assert.False(first.VisualAccepted);
        critic.Findings!["motion"] = new("passed", "Fixed");
        run = await UntilDirector(run, advice, r => SceneVideoLoop.State(r).Current == 1);
        var state = SceneVideoLoop.State(run);
        Assert.Equal(1, state.Current);
        Assert.True(state.Clips[0].Accepted);
        Assert.Equal(2, state.Clips[0].Takes.Count);
        Assert.Equal(2, renderer.Requests.Count);
        Assert.Equal(2, production.SpeechCalls);
        Assert.Equal(renderer.Keys[0], renderer.Requests[1].ReplacesJobKey);
        Assert.NotEqual(renderer.Keys[0], renderer.Keys[1]);
        Assert.Equal(renderer.Requests[0].Prompt, renderer.Requests[1].Prompt);
        Assert.Contains("physically consistent", renderer.Requests[1].BoundaryInstruction);
        Assert.DoesNotContain("private model detail", renderer.Requests[1].BoundaryInstruction);
        Assert.Contains(state.DirectorDecisions, d => d.Action.Contains("Correct motion") && d.Source.Contains("Planner"));
        Assert.Contains(state.DirectorDecisions, d => d.Action == "Select take 2");
        Assert.DoesNotContain("private model detail", JsonSerializer.Serialize(state.DirectorDecisions));
        Assert.Equal(1, advice.Calls);
        Assert.Empty(state.HumanNotes);
    }

    [Theory]
    [InlineData(false, false, 3, "motion", 0, 1)]
    [InlineData(true, true, 3, "motion", 0, 1)]
    [InlineData(true, false, 1, "motion", 0, 1)]
    [InlineData(true, false, 3, "approve", 1, 1)]
    [InlineData(true, false, 3, "identity", 1, 1)]
    [InlineData(true, false, 3, null, 1, 1)]
    [InlineData(true, false, 3, "escalate", 1, 1)]
    [InlineData(true, false, 3, "motion", 1, 2)]
    public async Task Director_enforces_consent_review_evidence_and_cost_limits(bool allow, bool manual,
        int limit, string? choice, int calls, int renders)
    {
        var run = await CrewRun(allow, manual, limit);
        var advice = new Advice(choice);
        run = await UntilDirector(run, advice, _ => false);
        Assert.Equal("continuity", run.Question?.Kind);
        Assert.Equal(calls, advice.Calls);
        Assert.Equal(renders, renderer.Requests.Count);
        Assert.False(SceneVideoLoop.State(run).Clips[0].Accepted);
        if (renders == 2) Assert.Contains(run.Question!.Choices, c => c.Id == "use-take-1");
    }

    [Fact]
    public async Task Director_does_not_apply_advice_if_memory_changed_during_review()
    {
        var advice = new Advice("motion");
        var run = await UntilDirector(await CrewRun(), advice, r => SceneVideoLoop.State(r).DirectorProposal != null);
        var clip = SceneVideoLoop.State(run).Clips[0];
        await memory.UpdatePromptMetadataAsync(run.WorkspaceId, clip.ShotId, "Edited during review", null, null);
        run = await ActorTick(run.Id, advisor: advice);
        Assert.Equal("conflict", run.Question?.Kind);
        Assert.Null(SceneVideoLoop.State(run).DirectorProposal);
        Assert.Single(renderer.Requests);
    }

    [Theory]
    [InlineData("recheck")]
    [InlineData(null)]
    public async Task Director_resolves_inconclusive_crew_findings_with_new_frames_even_if_advice_is_missing(string? choice)
    {
        var run = await CrewRun(allow: false);
        critic.Findings!["motion"] = new("uncertain", "Occluded");
        var advice = new Advice(choice);
        run = await UntilDirector(run, advice, r => SceneVideoLoop.State(r).Clips.FirstOrDefault()?.VisualRechecks == 1);
        Assert.Equal("critic", run.Phase);
        Assert.Equal(new[] { "recheck", "escalate" }, advice.Options);
        critic.Findings["motion"] = new("passed", "Clear");
        run = await UntilDirector(run, advice, r => SceneVideoLoop.State(r).Current == 1);
        Assert.Equal(1, SceneVideoLoop.State(run).Current);
        Assert.True(production.Shifted);
        Assert.Equal(1, production.SpeechCalls);
        Assert.Single(renderer.Requests);
        Assert.Equal(1, advice.Calls);
    }

    [Fact]
    public async Task Uncertain_submission_recovers_by_reading_the_same_key_without_a_second_put()
    {
        var run = await DirectorRun();
        renderer.SubmitError = new("private upstream detail", "submission_uncertain");
        run = await UntilDirector(run, new(null), r => r.Phase == "poll");
        Assert.Equal("poll", run.Phase);
        renderer.PollStatus = "completed";
        MakeDue(run.Id);
        run = await ActorTick(run.Id);
        Assert.Equal("critic", run.Phase);
        Assert.Equal(1, renderer.CheckCount);
        Assert.Equal(Assert.Single(renderer.Keys), SceneVideoLoop.RenderKey(run, SceneVideoLoop.State(run)));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(SceneVideoLoop.State(run).DirectorDecisions));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Director_verifies_the_previous_ending_once_before_the_next_shot(bool resolved)
    {
        var run = await DirectorRun();
        critic.EndingStatus = "uncertain";
        run = await UntilDirector(run, new(null), r => r.Phase == "ending-recheck");
        Assert.Equal("ending-recheck", run.Phase);
        if (resolved) critic.EndingStatus = "observed";
        run = await ActorTick(run.Id);
        Assert.True(production.Shifted);
        Assert.Single(renderer.Requests);
        if (resolved)
        {
            Assert.Null(run.Question);
            run = await ActorTick(run.Id);
            Assert.Equal("commit", run.Phase);
        }
        else Assert.Equal("boundary", run.Question?.Kind);
    }
}
