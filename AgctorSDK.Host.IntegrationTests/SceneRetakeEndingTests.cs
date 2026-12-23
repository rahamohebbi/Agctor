using System.Text.Json;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.VideoWorkflow;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed partial class SceneVideoWorkflowTests
{
    private const string BothHands = "Keep the right hand raised with the bird visibly perched on the open palm throughout. " +
        "The left arm hangs naturally with its hand clearly visible as the camera pulls back. Preserve the city reveal.";
    private const string Reveal = "Begin directly behind the robot, looking along the raised arm. " +
        "At 30.04s the tower pulses. The camera rises smoothly behind the robot, revealing the extraordinary scale of the city. " +
        "Two tiny characters against an enormous world. Thousands of windows brighten. " +
        "Return to an intimate composition behind the pair. Both remain completely still, listening.";

    [Fact]
    public async Task Foreground_retake_changes_only_the_film_camera_and_review_copy()
    {
        var ws = await memory.CreateAsync("Reveal");
        ws = await memory.ApplyPromptAsync(ws.Id, new("shot", ScenePromptReducer.Revision(ws),
            Reveal, "Shot", "model", new([], [], []), DurationSeconds: 10));
        var revision = ScenePromptReducer.Revision(ws);
        var original = SceneVideoPromptBuilder.Prepare(ws, "shot", revision, []);
        var framed = SceneVideoPromptBuilder.Prepare(ws, "shot", revision, [], protectForeground: true);
        Assert.Equal(original.Prompt, framed.Prompt);
        Assert.Contains(Reveal, original.FilmPrompt);
        Assert.Equal(Reveal, (await memory.GetAsync(ws.Id)).Prompts!.Single().Prompt);
        var clip = new SceneVideoClip { ShotId = "shot", Prompt = Reveal, VideoPrompt = framed.Prompt,
            RetakeInstruction = BothHands, DurationSeconds = 10 };
        var state = new SceneVideoState {
            Input = new("r", ws.Id, "Film", StoryMode: "continue", ReplaceClipIndex: 4),
            Clips = [clip], Retake = new("shot", "before", "key", "next", 10, .5, .666)
        };
        SceneRetakeComposition.Plan(state, clip);
        Assert.True(clip.ProtectForeground);
        Assert.Contains("feet visibly touching the same palm", clip.RetakeFraming!.Direction);
        Assert.Contains(state.DirectorDecisions, d => d.ClipIndex == 4 && d.Outcome.Contains("both hands"));
        foreach (var prompt in new[] { framed.FilmPrompt!, SceneBoundaryGuidance.RenderPrompt(state, clip) })
        {
            Assert.DoesNotContain("tiny characters", prompt);
            Assert.DoesNotContain("Begin directly behind", prompt);
            Assert.DoesNotContain("camera rises", prompt);
            Assert.Contains("At 30.04s the tower pulses.", prompt);
            Assert.Contains("revealing the extraordinary scale of the city", prompt);
            Assert.Contains("Thousands of windows brighten.", prompt);
            Assert.Contains("Both remain completely still, listening.", prompt);
        }
    }

    [Theory]
    [InlineData("Keep both of Ava’s hands clearly visible.")]
    [InlineData("Keep both hands in frame.")]
    [InlineData("Keep both of the robot's hands visible through the final frame.")]
    public void A_two_hand_hold_protects_the_reveal_and_requires_separate_visual_checks(string note)
    {
        var clip = new SceneVideoClip { ShotId = "shot", Prompt = Reveal, RetakeInstruction = note,
            VideoPrompt = "SHOT ACTION" + Environment.NewLine + Reveal };
        var state = new SceneVideoState {
            Input = new("r", "w", "Film"), Clips = [clip], Retake = new("shot", null, null, null, 10, 0, 1)
        };
        SceneRetakeComposition.Plan(state, clip);
        Assert.True(clip.ProtectForeground);
        Assert.Contains("outside the crop", clip.RetakeFraming!.Direction);
        Assert.Contains("below the lower hand", clip.RetakeFraming.Direction);
        var review = SceneBoundaryGuidance.RenderPrompt(state, clip);
        Assert.Contains("verify left and right hands separately", review);
        Assert.DoesNotContain("rear three-quarter", review);
        Assert.DoesNotContain("tiny characters", review);
        Assert.DoesNotContain("verify left and right hands", SceneBoundaryGuidance.Instruction(state, clip));
    }

    [Theory]
    [InlineData("Keep both hands visible for the first second. Then hide one behind her back.")]
    [InlineData("Do not keep both hands visible.")]
    [InlineData("Keep the bird perched throughout the first second. Then let it fly away.")]
    [InlineData("Keep the bird visible through the final frame as a silhouette.")]
    [InlineData("Show the characters as tiny figures. Keep the bird perched throughout.")]
    [InlineData("Change the color of the scarf.")]
    public void Ordinary_or_intentionally_distant_retake_preserves_camera(string note)
    {
        var clip = new SceneVideoClip { ShotId = "shot", Prompt = Reveal, RetakeInstruction = note };
        var state = new SceneVideoState {
            Input = new("r", "w", "Film"), Clips = [clip], Retake = new("shot", null, null, null, 10, 0, 1)
        };
        SceneRetakeComposition.Plan(state, clip);
        Assert.False(clip.ProtectForeground);
    }

    [Theory]
    [InlineData("The camera slowly pulls back to an extreme wide shot, revealing the valley. The characters become tiny silhouettes against the skyline.")]
    [InlineData("Camera zooms out to reveal the valley. Both distant figures against the skyline.")]
    public void Reframing_preserves_the_reveal_without_shrinking_the_subjects(string action)
    {
        var result = SceneRetakeComposition.ForForeground("SHOT ACTION" + Environment.NewLine + action, action);
        Assert.Contains("foreground", result);
        Assert.Contains("valley", result);
        Assert.Contains("skyline", result);
        Assert.DoesNotContain("pulls back", result);
        Assert.DoesNotContain("zooms out", result);
        Assert.DoesNotContain("tiny silhouettes", result);
        Assert.DoesNotContain("distant figures", result);
    }

    [Fact]
    public void Reframing_does_not_edit_spoken_words_or_scene_facts()
    {
        var action = "Dialogue: “Two tiny characters against an enormous world.”\n" +
            "<d>Two tiny characters against an enormous world.</d>\nTwo tiny characters walk through the door.";
        var prompt = "SHOT ACTION" + Environment.NewLine + action + "\n\nEND OF SHOT\nTwo tiny characters against a tower.";
        Assert.Equal(prompt, SceneRetakeComposition.ForForeground(prompt, action));
    }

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
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Retake_protects_the_ending_on_regenerate_and_allows_only_one_opted_in_retry(
        bool automatic, bool failsAgain, bool obscuredHand = false)
    {
        var note = obscuredHand ? BothHands : "Keep the bird perched on his open palm throughout. Preserve the city reveal.";
        var run = await ProductionRun(false);
        var ws = await memory.GetAsync(run.WorkspaceId);
        ws = await memory.ApplyPromptAsync(ws.Id, new("active", ScenePromptReducer.Revision(ws),
            "Reveal the city.", "Active", "model", new([], [], []), DurationSeconds: 10));
        if (obscuredHand && !automatic)
            ws = await memory.SaveRetakeInstructionAsync(ws.Id, "active", ScenePromptReducer.Revision(ws), note);
        production.Retake = new("active", "before", "before-key", "next", 10, .33, .66);
        production.Anchors[3] = new(3, 10, "Distant city", "next", ["a", "b", "c"],
            Opening: new(["a", "b", "c"], [0, .3, .6]));
        production.Scan = new(240, 10, []);
        critic.Framing = new(false, "The following frame looks compatible.");
        critic.Status = "concerns";
        critic.CreatorCheck = new("concerns", "The perch disappears.");
        critic.Findings = SceneFilmQuality.Axes.ToDictionary(a => a, _ => new FilmFinding("passed", "Clear"));
        critic.Findings["motion"] = new("concerns", "Private review text", 8.5);
        if (obscuredHand)
        {
            critic.Findings["motion"] = new("concerns", "Private review text", 2.25);
            critic.Findings["anatomy"] = new("uncertain", "Hidden by framing", 5.042);
            critic.Findings["photography"] = new("concerns", "Contact too small", 8.5);
            critic.Findings["audience"] = new("concerns", "Unreadable", 9.75);
        }
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.WorkspaceRevision = ScenePromptReducer.Revision(ws);
        state.Input = state.Input with {
            RetakeId = "original", TotalSeconds = 10, ClipSeconds = 10, ReplaceClipIndex = 2,
            ContinuityMedia = "original", KeepLaterClips = true, ProjectId = Guid.NewGuid().ToString("N"),
            RetakeInstruction = obscuredHand && !automatic ? null : note, FilmQuality = true, DirectorMode = automatic, AllowDirectorRetake = automatic
        };
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Retake ready");
        for (var i = 0; i < 45 && run.Status != "waiting" && renderer.Requests.Count < 2; i++)
            run = await ActorTick(run.Id);
        if (!automatic)
        {
            Assert.Single(renderer.Requests);
            Assert.Equal("continuity", run.Question!.Kind);
            if (obscuredHand)
            {
                var saved = SceneVideoLoop.State(run);
                var first = saved.Clips.Single();
                Assert.Empty(SceneDirectorRecovery.Options(saved, first));
                // Enabling a retry still requires independent evidence. An
                // unrelated uncertain check cannot be excused as hidden anatomy.
                saved.Input = saved.Input with { DirectorMode = true, RetakeInstruction = note, AllowDirectorRetake = true };
                Assert.Contains("protect-ending", SceneDirectorRecovery.Options(saved, first));
                var findings = first.Takes.Single().Findings;
                findings["identity"] = new("uncertain", "Bad identity", 4);
                Assert.Empty(SceneDirectorRecovery.Options(saved, first));
                findings["identity"] = new("passed", "Clear");
                findings["photography"] = new("passed", "Clear");
                Assert.Empty(SceneDirectorRecovery.Options(saved, first));
            }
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
        Assert.Contains(obscuredHand ? "Before 2.25s" : "Before 8.5s", retry.BoundaryInstruction);
        Assert.True(retry.ProtectForeground);
        Assert.DoesNotContain("obstacles", retry.BoundaryInstruction);
        if (obscuredHand)
        {
            Assert.Contains("shoulder to fingertips", retry.BoundaryInstruction);
            Assert.Contains("Hold subject size and angle steady", retry.BoundaryInstruction);
            Assert.DoesNotContain("Settle the camera early", renderer.Requests[0].BoundaryInstruction);
        }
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
