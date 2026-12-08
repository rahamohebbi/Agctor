using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Host.Services.VideoWorkflow;
using Xunit;
namespace AgctorSDK.Host.IntegrationTests;

public sealed class SceneBoundaryMemoryTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), "boundaries-" + Guid.NewGuid().ToString("N") + ".db");
    [Fact]
    public async Task Observations_are_lookupable_by_shot_and_take_without_rewriting_planned_state()
    {
        var store = new SqliteSceneMemoryStore(path);
        var workspace = await store.CreateAsync("Garden");
        workspace = await store.ApplyPromptAsync(workspace.Id, new("shot", ScenePromptReducer.Revision(workspace), "Enter", "Entrance", "plan-model", new([], [], []), DurationSeconds: 15));
        var revision = ScenePromptReducer.Revision(workspace);
        var item = new SceneBoundaryObservation("shot", "run-1-1", DateTimeOffset.UtcNow, "vision-model", [13.5, 14.25, 14.95],
            new("observed", "Inside greenhouse", "Moving toward bench", "Pot in arms", "Entered greenhouse", "Rear view"), MediaDurationSeconds: 15);
        await store.SaveBoundaryAsync(workspace.Id, item); await store.SaveBoundaryAsync(workspace.Id, item);
        await store.SaveBoundaryAsync(workspace.Id, item with { RenderKey = "run-1-2" });
        store = new SqliteSceneMemoryStore(path);
        Assert.Equal(revision, ScenePromptReducer.Revision(await store.GetAsync(workspace.Id)));
        Assert.Equal(2, (await store.ReadBoundariesAsync(workspace.Id)).Count);
        Assert.Equal(item, Assert.Single(await store.ReadBoundariesAsync(workspace.Id, "shot", "run-1-1")) with { SampleSeconds = item.SampleSeconds });
        Assert.Empty(await store.ReadBoundariesAsync(workspace.Id, "another-shot"));
        var other = await store.CreateAsync("Other"); Assert.Empty(await store.ReadBoundariesAsync(other.Id));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.SaveBoundaryAsync(other.Id, item));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveBoundaryAsync(workspace.Id, item with { SampleSeconds = [14, 13, 12] }));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveBoundaryAsync(workspace.Id, item with { SampleSeconds = [14, 15, 16] }));
        await store.SaveBoundaryAsync(workspace.Id, item with { RenderKey = "run-1-3", MediaDurationSeconds = 15.083, SampleSeconds = [13.583, 14.333, 15.033] });
        Assert.Equal(3, (await store.ReadBoundariesAsync(workspace.Id)).Count);
        await store.DeleteShotAsync(workspace.Id, "shot", revision);
        Assert.Empty(await store.ReadBoundariesAsync(workspace.Id));
    }
    [Fact]
    public void Retired_take_observations_never_guide_a_new_take()
    {
        var previous = new SceneVideoClip { ShotId = "run-1", RenderAttempt = 2, Boundary = new("run-1", "run-1-1", DateTimeOffset.UtcNow,
            "vision", [13, 14, 14.9], new("observed", "SECRET OLD POSITION", "Walking", "Pot", "Entered", "Rear")) };
        var next = new SceneVideoClip { ShotId = "run-2", VideoPrompt = "Place pot", Prompt = "Place pot" };
        var state = new SceneVideoState { Current = 1, Clips = [previous, next], Input = new("r", "w", "Story") };
        var instruction = SceneBoundaryGuidance.Instruction(state, next);
        Assert.DoesNotContain("SECRET OLD POSITION", instruction);
        Assert.Contains("unverified", instruction);
    }

    [Fact]
    public void Continue_run_clip_one_uses_prior_film_observed_boundary_guidance()
    {
        var priorBoundary = new SceneBoundaryObservation(
            "prev-shot-2", "prev-run-2-1", DateTimeOffset.UtcNow, "vision-model", [13.5, 14.25, 14.95],
            new("observed", "Fox beside glowing moonflower", "Looking up toward balcony", "Blue scarf around neck", "Garden bloomed", "Low angle medium shot"),
            MediaDurationSeconds: 15);
        var clip3 = new SceneVideoClip { ShotId = "run-3-1", VideoPrompt = "Camera rises to the moon", Prompt = "Camera rises to the moon" };
        var state = new SceneVideoState
        {
            Current = 0,
            Clips = [clip3],
            Input = new("r3", "w", "Zoom to the moon", StoryMode: "continue"),
            PriorFilmBoundary = priorBoundary,
        };
        var instruction = SceneBoundaryGuidance.Instruction(state, clip3);
        Assert.NotNull(instruction);
        Assert.Contains("CONTINUE THE OBSERVED MOVEMENT", instruction);
        Assert.Contains("Fox beside glowing moonflower", instruction);
        Assert.Contains("Lock frame 1", instruction);
    }

    [Fact]
    public async Task Camera_track_and_measured_camera_trajectory_roundtrip_and_drive_transition_guidance()
    {
        var store = new SqliteSceneMemoryStore(path);
        var workspace = await store.CreateAsync("Skyline");
        workspace = await store.ApplyPromptAsync(workspace.Id, new("shot-2", ScenePromptReducer.Revision(workspace),
            "Slow tilt up from balcony to skyline", "Clip 2", "plan-model", new([], [], []), DurationSeconds: 15));

        var camTrack = new SceneCameraTrack("tilt-up", "slowly tilting upward toward the full moon", "slow", "wide balcony skyline",
            "Continue the gentle upward tilt toward the moon before slowly zooming in.");
        var openCam = new SceneCameraMotionEvidence("static", 0.0, 0.0, 0.0, "still", 1.0, true);
        var endCam = new SceneCameraMotionEvidence("tilt-up", 0.0, -0.11, 0.01, "slow", 0.94, true);
        var obs = new SceneBoundaryObservation("shot-2", "run-2-1", DateTimeOffset.UtcNow, "vision-model", [13.5, 14.25, 14.95],
            new("observed", "Balcony railing with fox looking up", "Camera rising gently", "None", "Skyline revealed", "Wide low-angle", camTrack),
            MediaDurationSeconds: 15, OpeningCamera: openCam, EndingCamera: endCam);

        await store.SaveBoundaryAsync(workspace.Id, obs);
        store = new SqliteSceneMemoryStore(path);
        var loaded = Assert.Single(await store.ReadBoundariesAsync(workspace.Id, "shot-2", "run-2-1"));
        Assert.Equal("tilt-up", loaded.Ending.CameraTrack!.Movement);
        Assert.Equal("slow", loaded.Ending.CameraTrack.Speed);
        Assert.Equal("tilt-up", loaded.EndingCamera!.Movement);
        Assert.Equal(-0.11, loaded.EndingCamera.TiltY);

        var clip3 = new SceneVideoClip { ShotId = "run-3-1", VideoPrompt = "Zoom to moon", Prompt = "Zoom to moon" };
        var state = new SceneVideoState
        {
            Current = 0,
            Clips = [clip3],
            Input = new("r3", workspace.Id, "Smooth zoom into moon", StoryMode: "continue"),
            PriorFilmBoundary = loaded,
        };
        var instruction = SceneBoundaryGuidance.Instruction(state, clip3);
        Assert.NotNull(instruction);
        Assert.Contains("CAMERA MOVEMENT TRANSITION", instruction);
        Assert.Contains("tilt-up", instruction);
        Assert.Contains("Continue the gentle upward tilt toward the moon", instruction);
        Assert.Contains("Never abruptly reverse camera direction", instruction);
    }

    [Fact]
    public void Replace_clip1_keep_later_builds_target_ending_anchor_guidance_without_prior_block()
    {
        var clip2Opening = new SceneBoundaryState(
            "observed",
            "Baker standing at wooden counter",
            "Reaching toward warm loaf",
            "Flour-dusted apron",
            "Loaf resting on counter",
            "Medium close-up",
            new SceneCameraTrack("dolly-in", "gently pushing toward counter", "slow", "medium close-up", "Ease into a slow push toward the counter."));
        var clip2Cam = new SceneCameraMotionEvidence("zoom-in", 0.0, 0.0, 0.05, "slow", 0.92, true);
        var clip1 = new SceneVideoClip { ShotId = "run-1", VideoPrompt = "Opening bakery shot", Prompt = "Opening bakery shot" };
        var state = new SceneVideoState
        {
            Current = 0,
            Clips = [clip1],
            Input = new("r-clip1", "w", "Replace clip 1", StoryMode: "continue", ReplaceClipIndex: 1, KeepLaterClips: true),
            NextFilmAnchor = new SceneFilmAnchor(2, "shot-2", "Baker slices loaf", 5, clip2Opening, clip2Cam),
        };

        var instruction = SceneBoundaryGuidance.Instruction(state, clip1);
        Assert.NotNull(instruction);
        Assert.DoesNotContain("CONTINUE THE OBSERVED MOVEMENT", instruction);
        Assert.Contains("TARGET ENDING ANCHOR (FOLLOWING CLIP 2 OPENING)", instruction);
        Assert.Contains("Baker standing at wooden counter", instruction);
        Assert.Contains("CLOSING CAMERA HANDOFF", instruction);
        Assert.Contains("Ease into a slow push toward the counter", instruction);
    }

    [Fact]
    public void Replace_clip2_keep_later_bridges_prior_ending_and_next_opening_guidance()
    {
        var clip1Ending = new SceneBoundaryObservation(
            "shot-1", "prev-1-1", DateTimeOffset.UtcNow, "vision", [3.5, 4.25, 4.95],
            new("observed", "Traveler stepping through stone arch", "Walking right", "Lantern in left hand", "Entered courtyard", "Wide establishing"),
            MediaDurationSeconds: 5);
        var clip3Opening = new SceneBoundaryState(
            "observed",
            "Traveler kneeling by the fountain",
            "Setting lantern on rim",
            "Lantern in left hand",
            "Reached fountain",
            "Low angle medium shot",
            new SceneCameraTrack("pan-right", "slowly panning right across fountain", "slow", "medium shot", "Continue slow rightward pan into fountain."));
        var clip2 = new SceneVideoClip { ShotId = "run-2", VideoPrompt = "Cross courtyard to fountain", Prompt = "Cross courtyard to fountain" };
        var state = new SceneVideoState
        {
            Current = 0,
            Clips = [clip2],
            Input = new("r-clip2", "w", "Replace clip 2", StoryMode: "continue", ReplaceClipIndex: 2, KeepLaterClips: true),
            PriorFilmBoundary = clip1Ending,
            NextFilmAnchor = new SceneFilmAnchor(3, "shot-3", "Traveler lights fountain", 5, clip3Opening, null),
        };

        var instruction = SceneBoundaryGuidance.Instruction(state, clip2);
        Assert.NotNull(instruction);
        Assert.Contains("CONTINUE THE OBSERVED MOVEMENT", instruction);
        Assert.Contains("Traveler stepping through stone arch", instruction);
        Assert.Contains("TARGET ENDING ANCHOR (FOLLOWING CLIP 3 OPENING)", instruction);
        Assert.Contains("Traveler kneeling by the fountain", instruction);
        Assert.Contains("CLOSING CAMERA HANDOFF", instruction);
    }
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (File.Exists(path)) File.Delete(path); }
}
