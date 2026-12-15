using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.VideoWorkflow;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class SceneSpatialBlockingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static SceneVideoState Stage(SceneVec3 start, SceneVec3 end, params SceneAnchoredFurniture[] furniture)
    {
        SceneVerifiedCameraShot camera = new("camera", 10, 20, "MS", "EyeLevel", "Follow", "Track", 35,
            start, end, start, end, 0, 0, "subject", "dolly-in", "Blend", 1.4,
            "Smooth blend transition (11s) into 34mm MS; Lee stays left-third (u=02f).");
        return new()
        {
            Input = new("req", "ws", "Replace clip 2", 10, 10, ReplaceClipIndex: 2, KeepLaterClips: true),
            VerifiedSetBlueprints = [new("ws", "studio", "Studio", "InteriorRoom", 5.8, 6.2, 3, "warm", [], furniture, Now)],
            VerifiedShotStagings = [new("ws", "shot", "stage", 1, 30, 1, 100,
                [new("subject", "Lee", start, 0, end, 0, "standing", null, null, null, null)],
                [camera], null, "", Now, ["0s-15.6s: Lee approaches", "15.6s-30s: Lee sits"])],
            Clips = [new() { ShotId = "s", DurationSeconds = 10, Prompt = "Lee approaches the chair." }],
            ReplacementStageWindow = new(1d/3, 2d/3)
        };
    }

    [Theory]
    [InlineData(1, "room-right")]
    [InlineData(-1, "room-left")]
    public void Clip_two_uses_the_open_aisle_and_local_timing(double side, string aisle)
    {
        var state = Stage(new(side*1.95,0,1.95), new(side*1.064,0,-2.5),
            new SceneAnchoredFurniture("d","Writing Desk","Desk",new(0,0,-2.5),0,new(1.35,.76,.7)),
            new SceneAnchoredFurniture("c","Desk Chair","Chair",new(side*1.085,0,-2.5),-Math.PI/2,new(.52,.88,.52)));
        var result = SceneBoundaryGuidance.Instruction(state, state.Clips[0])!;
        Assert.Contains(aisle + " end of Writing Desk", result);
        Assert.Contains("Reach Desk Chair", result);
        Assert.Contains("0s-5.6s: Lee approaches", result);
        Assert.Contains("5.6s-10s: Lee sits", result);
        Assert.DoesNotContain("travels", result);
        Assert.DoesNotContain("02f", result);
        Assert.Contains("1.4s", result);
        state.Clips[0].VisualRetries++;
        Assert.Contains("Leave extra space", SceneBoundaryGuidance.Instruction(state, state.Clips[0]));
    }

    [Theory]
    [InlineData(0, 3, .3)]
    [InlineData(1.57079632679, .3, 3)]
    public void A_rotated_barrier_near_one_wall_leaves_only_one_clear_route(double angle, double width, double depth)
    {
        var state = Stage(new(0,0,2), new(0,0,-2),
            new SceneAnchoredFurniture("b","Divider","Panel",new(-1.1,0,0),angle,new(width,2,depth)));
        var direction = Stage3DVideoChoreographyCompiler.BuildRenderGuidanceBlock(state, 0);
        Assert.Contains("room-right end of Divider", direction);
    }

    [Fact]
    public void A_full_width_counter_must_not_invent_a_walkable_gap()
    {
        var state = Stage(new(0,0,2), new(0,0,-2),
            new SceneAnchoredFurniture("b","Counter","Counter",new(0,0,0),0,new(5.8,1,.6)));
        Assert.Contains("stop on the accessible side", Stage3DVideoChoreographyCompiler.BuildRenderGuidanceBlock(state, 0));
    }

    [Fact]
    public void Whole_stage_distance_is_in_metres_and_not_a_literal_digit()
    {
        var state = Stage(new(0,0,2), new(0,0,-2.54));
        state.ReplacementStageWindow = null;
        var plan = Stage3DVideoChoreographyCompiler.BuildPlannerDirectives(state, [30])!;
        Assert.Contains("4.5m", plan.Single().SubjectBlockingDirective);
    }

    [Fact]
    public void Solved_motion_follows_the_recorded_side_and_does_not_repeat_in_a_stationary_clip()
    {
        var state = Stage(new(0,0,2), new(0,0,-2),
            new SceneAnchoredFurniture("b","Island","Counter",new(0,0,0),0,new(1.6,1,.6)));
        var stage = state.VerifiedShotStagings!.Single();
        var subject = stage.EntityTransforms.Single() with {
            MotionPath = [new(0, new(0,0,2)),new(10, new(0,0,2)), new(13, new(1.4,0,1)),
                new(16, new(1.4,0,-1)),new(20, new(0,0,-2)),new(30,new(0,0,-2))]
        };
        state.VerifiedShotStagings = [stage with { EntityTransforms = [subject], ActionBeats = null }];
        Assert.Contains("room-right end of Island", Stage3DVideoChoreographyCompiler.BuildRenderGuidanceBlock(state, 0));
        state.ReplacementStageWindow = new(2d/3, 1);
        Assert.DoesNotContain("round the outside", Stage3DVideoChoreographyCompiler.BuildRenderGuidanceBlock(state, 0));
    }

    [Fact]
    public void Retake_replays_only_the_active_prefix_and_preserves_the_canonical_draft()
    {
        string[] ids = ["opening", "stale", "ending", "retake"];
        string[] poses = ["at door", "old chair", "already seated", "taking seat"];
        var shots = ids.Select((id, i) => new ScenePromptRecord(id, "s", "Lee moves", "fake", i+1, i+1, Now)).ToArray();
        var facts = ids.Select((id, i) => new SceneFact(i+1, "actor", "pose", poses[i], "", Now, PromptId:id)).ToArray();
        var previousSpeech = new SceneFact(1, "actor", "speech", "Previous dialogue", "", Now, PromptId:"opening");
        var ws = new SceneWorkspace("w", "film", Now, [new("actor","Lee","character")], [previousSpeech, .. facts], shots);
        var rev = ScenePromptReducer.Revision(ws);
        var original = SceneVideoPromptBuilder.Prepare(ws, "retake", rev);
        var retake = SceneVideoPromptBuilder.Prepare(ws, "retake", rev, ["opening"]);
        Assert.Equal(original.Prompt, retake.Prompt);
        Assert.Contains("already seated", original.Prompt);
        Assert.Contains("at door", retake.FilmPrompt);
        Assert.Contains("taking seat", retake.FilmPrompt);
        Assert.DoesNotContain("already seated", retake.FilmPrompt);
        Assert.DoesNotContain("old chair", retake.FilmPrompt);
        Assert.DoesNotContain("Previous dialogue", retake.FilmPrompt);
        Assert.DoesNotContain("at door", SceneVideoPromptBuilder.Prepare(ws, "retake", rev, []).FilmPrompt);
    }
}
