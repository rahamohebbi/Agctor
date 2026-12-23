using System.Text.Json;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Host.Services.VideoWorkflow;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed partial class SceneVideoWorkflowTests
{
    [Theory]
    [InlineData(true, .821, "slow zoom-in")]
    [InlineData(false, .821, "static")]
    [InlineData(true, .4, "static")]
    public void Camera_handoff_uses_consistent_motion_when_the_caption_is_static(bool consistent, double stability, string expected)
    {
        var clip = new SceneVideoClip { ShotId = "current", VideoPrompt = "Reveal the city.", RetakeInstruction = "Keep the bird perched throughout." };
        var state = new SceneVideoState {
            Input = new("r", "w", "Film", StoryMode: "continue", ReplaceClipIndex: 4),
            Clips = [clip], Retake = new("current", "before", "key", "next", 10, .5, .666),
            PriorFilmBoundary = new("before", "key", DateTimeOffset.UtcNow, "vision", [8.5, 9.25, 9.75],
                new("observed", "Cyno in profile", "listening", "bird", "perched", "close-up",
                    new("static", "left", "still", "close-up", "Freeze the camera.")),
                EndingCamera: new("zoom-in", -.025, 0, .048, "slow", stability, consistent))
        };
        clip.CrewBrief["camera-plan"] = SceneFilmQuality.Brief("camera-plan", state, clip);
        var text = SceneBoundaryGuidance.Instruction(state, clip)!;
        Assert.Contains(expected, text);
        if (expected != "static")
        {
            Assert.Contains("incoming zoom-in at slow speed", clip.CrewBrief["camera-plan"]);
            Assert.DoesNotContain("static", text);
            Assert.DoesNotContain("Freeze the camera", text);
            Assert.Equal("static", state.PriorFilmBoundary.Ending.CameraTrack!.Movement);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Retake_protects_the_ending_on_regenerate_and_allows_only_one_opted_in_retry(bool automatic, bool failsAgain)
    {
        const string note = "Keep the bird perched on his open palm throughout. Preserve the city reveal.";
        var run = await ProductionRun(false);
        var ws = await memory.GetAsync(run.WorkspaceId);
        ws = await memory.ApplyPromptAsync(ws.Id, new("active", ScenePromptReducer.Revision(ws),
            "Reveal the city.", "Active", "model", new([], [], []), DurationSeconds: 10));
        production.Retake = new("active", "before", "before-key", "next", 10, .33, .66);
        production.Anchors[3] = new(3, 10, "Distant city", "next", ["a", "b", "c"],
            Opening: new(["a", "b", "c"], [0, .3, .6]));
        production.Scan = new(240, 10, []);
        critic.Framing = new(false, "The following frame looks compatible.");
        critic.Status = "concerns";
        critic.CreatorCheck = new("concerns", "The perch disappears.");
        critic.Findings = SceneFilmQuality.Axes.ToDictionary(a => a, _ => new FilmFinding("passed", "Clear"));
        critic.Findings["motion"] = new("concerns", "Private review text", 8.5);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.WorkspaceRevision = ScenePromptReducer.Revision(ws);
        state.Input = state.Input with {
            RetakeId = "original", TotalSeconds = 10, ClipSeconds = 10, ReplaceClipIndex = 2,
            ContinuityMedia = "original", KeepLaterClips = true, ProjectId = Guid.NewGuid().ToString("N"),
            RetakeInstruction = note, FilmQuality = true, DirectorMode = true, AllowDirectorRetake = automatic
        };
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Retake ready");
        for (var i = 0; i < 45 && run.Status != "waiting" && renderer.Requests.Count < 2; i++)
            run = await ActorTick(run.Id);
        if (!automatic)
        {
            Assert.Single(renderer.Requests);
            Assert.Equal("continuity", run.Question!.Kind);
            run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "regenerate", null));
            for (var i = 0; i < 20 && renderer.Requests.Count < 2; i++) run = await ActorTick(run.Id);
        }
        Assert.Equal(2, renderer.Requests.Count);
        var retry = renderer.Requests[1];
        Assert.NotEqual(true, renderer.Requests[0].RelaxClosingAnchor);
        Assert.True(retry.RelaxClosingAnchor);
        Assert.Equal(renderer.Requests[0].Prompt, retry.Prompt);
        Assert.Equal(renderer.Keys[0], retry.ReplacesJobKey);
        Assert.Contains(note, retry.BoundaryInstruction);
        Assert.Contains("Before 8.5s", retry.BoundaryInstruction);
        Assert.DoesNotContain("Private review text", retry.BoundaryInstruction);
        Assert.DoesNotContain("TARGET ENDING ANCHOR", retry.BoundaryInstruction);
        if (!failsAgain)
        {
            critic.Status = "passed";
            critic.CreatorCheck = new("passed", "Visible throughout.");
            critic.Findings["motion"] = new("passed", "Clear");
        }
        for (var i = 0; i < 40 && !run.IsTerminal && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal(2, renderer.Requests.Count);
        Assert.Equal(2, critic.Calls);
        Assert.Contains(SceneVideoLoop.State(run).DirectorDecisions, d => d.Phase == "retake-recovery");
        Assert.Equal(automatic && !failsAgain ? "completed" : "waiting", run.Status);
        if (run.Status == "waiting") Assert.Contains(run.Question!.Choices, c => c.Id == "use-take-1");
    }
}
