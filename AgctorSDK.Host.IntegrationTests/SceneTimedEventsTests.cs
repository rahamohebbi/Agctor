using System.Net;
using System.Net.Http.Json;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Tools.Implementations;
using AgctorSDK.Core.Tools.Models;
using AgctorSDK.Host.Models.SceneMemory;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.VideoWorkflow;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class SceneTimedEventsTests
{
    private static SceneWorkspace Story() {
        var w = new SceneWorkspace("w", "Sword", DateTimeOffset.UtcNow, [new("ryan", "Ryan", "Character"), new("sword", "Sword", "Object")], []);
        return ScenePromptReducer.Apply(w, new("shot", ScenePromptReducer.Revision(w), "Ryan lifts the sword.", "Lift", "test", new([], [], [], []), DurationSeconds: 10));
    }
    private static SceneTimedEvent Event(string id = "event", long start = 4000, long end = 7000) => new(id, "action", "Ryan lifts the sword", new(start, end), ["ryan", "sword"]);
    private static SceneWorkspace Save(SceneWorkspace w, SceneTimedEvent e) => SceneTimedEvents.Save(w, "shot", ScenePromptReducer.Revision(w), e);

    [Fact]
    public void Search_combines_names_text_kind_and_half_open_overlap_with_stable_pagination() {
        var w = Save(Save(Story(), Event("one", 2000, 5000)), Event("two", 5000, 7000));
        Assert.Equal(2, SceneTimedEvents.Query(w, new(Text: "RYAN sword", EntityId: "sword", Kind: "action", Overlap: new(4000, 7000))).Total);
        Assert.Equal("two", Assert.Single(SceneTimedEvents.Query(w, new(Overlap: new(5000, 7000))).Matches).Event.Id);
        Assert.Empty(SceneTimedEvents.Query(w, new(Overlap: new(7000, 8000))).Matches);
        Assert.Equal("two", Assert.Single(SceneTimedEvents.Query(w, new(Offset: 1, Limit: 1)).Matches).Event.Id);
        Assert.Empty(SceneTimedEvents.Query(w, new(EntityId: "missing")).Matches);
        Assert.Throws<ArgumentException>(() => SceneTimedEvents.Query(w, new(Overlap: new(7000, 4000))));
        Assert.Throws<ArgumentException>(() => SceneTimedEvents.Query(w, new(Limit: 201)));
        Assert.Throws<InvalidOperationException>(() => SceneTimedEvents.Query(w, new(ExpectedRevision: "stale")));
    }

    [Fact]
    public void Rational_clocks_are_preserved_and_take_observations_never_replace_planned_events() {
        var planned = Event() with { Timing = new(120, 210, 30000, 1001), Protected = true, Before = "Sword down", After = "Sword raised" };
        var w = Save(Story(), planned);
        Assert.Throws<ArgumentException>(() => Save(w, planned with { Status = "confirmed", TakeId = "take-1" }));
        w = Save(w, Event("observed") with { Status = "confirmed", TakeId = "take-1", Description = "Take-only observation", Timing = new(192000, 336000, 48000) });
        Assert.Equal(2, SceneTimedEvents.Query(w, new()).Total);
        Assert.Single(SceneTimedEvents.Query(w, new(TakeId: "take-1")).Matches);
        Assert.Equal(30000, w.Prompts![0].TimedEvents![0].Id == "event" ? w.Prompts[0].TimedEvents![0].Timing.RateNumerator : w.Prompts[0].TimedEvents![1].Timing.RateNumerator);
        var prompt = SceneVideoPromptBuilder.Prepare(w, "shot", ScenePromptReducer.Revision(w)).Prompt;
        Assert.Contains("4.004–7.007s", prompt);
        Assert.Contains("Sword down", prompt);
        Assert.DoesNotContain("Take-only observation", prompt);
        Assert.Throws<ArgumentException>(() => Save(w, Event("bad") with { Status = "confirmed" }));
        Assert.Throws<ArgumentException>(() => Save(w, Event("bad") with { TakeId = "take-1" }));
        Assert.Throws<ArgumentException>(() => Save(w, Event("bad", 0, 11000)));
        Assert.Throws<ArgumentException>(() => Save(w, Event("bad") with { EntityIds = ["future"] }));
    }

    [Fact]
    public void Revisions_and_relationships_are_checked_and_deletion_removes_links() {
        var original = Story(); var w = Save(original, Event());
        Assert.Throws<InvalidOperationException>(() => SceneTimedEvents.Save(w, "shot", ScenePromptReducer.Revision(original), Event()));
        w = Save(w, Event("sound") with { Kind = "sound", RelatedEventIds = ["event"] });
        Assert.Throws<ArgumentException>(() => Save(w, Event() with { Status = "confirmed", TakeId = "take" }));
        w = SceneTimedEvents.Delete(w, "shot", "event", ScenePromptReducer.Revision(w));
        Assert.Empty(Assert.Single(w.Prompts![0].TimedEvents!).RelatedEventIds!);
        Assert.Equal(original.History, w.History);
        Assert.Throws<KeyNotFoundException>(() => SceneTimedEvents.Delete(w, "shot", "missing", ScenePromptReducer.Revision(w)));
    }

    [Fact]
    public async Task Timings_persist_across_store_restart_and_are_available_to_agent_lookup() {
        var directory = Path.Combine(Path.GetTempPath(), "scene-timing-" + Guid.NewGuid().ToString("N"));
        try {
            var db = Path.Combine(directory, "scene.db");
            var store = new SqliteSceneMemoryStore(db);
            var w = await store.CreateAsync("Story");
            w = await store.AddEntityAsync(w.Id, "Ryan", "Character");
            var id = w.Entities.Single().Id;
            w = await store.ApplyPromptAsync(w.Id, new("shot", ScenePromptReducer.Revision(w), "Ryan smiles", "Smile", "test", new([], [], [], []), DurationSeconds: 10));
            w = await store.SaveTimedEventAsync(w.Id, "shot", ScenePromptReducer.Revision(w), Event() with { EntityIds = [id] });
            var revision = ScenePromptReducer.Revision(w);
            var reopened = new SqliteSceneMemoryStore(db);
            Assert.Equal(revision, ScenePromptReducer.Revision(await reopened.GetAsync(w.Id)));
            Assert.Single((await reopened.QueryAsync(w.Id, new(id))).TimedEvents!);
            var tool = new SceneMemoryQueryTool("timed-test", reopened);
            var result = await tool.Handle(new ToolRequest { Operation = "SearchEvents", Parameters = new Dictionary<string, object> { ["workspaceId"] = w.Id, ["text"] = "Ryan", ["startMs"] = 4500, ["endMs"] = 6000 } });
            Assert.True(result.IsSuccess, result.Error);
            Assert.Single(Assert.IsType<SceneTimedEventResult>(result.Output).Matches);
            await Assert.ThrowsAsync<ArgumentException>(() => reopened.UpdatePromptMetadataAsync(w.Id, "shot", "", "Smile", 3));
            await reopened.DeleteShotAsync(w.Id, "shot", revision);
            Assert.Empty(SceneTimedEvents.Query(await reopened.GetAsync(w.Id), new()).Matches);
        } finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Theory]
    [InlineData("00:04–00:07 Ryan speaks", true)]
    [InlineData("From 4 to 7 seconds Ryan speaks", true)]
    [InlineData("from 4 seconds to 7 seconds", true)]
    [InlineData("00:00:04–00:00:07", true)]
    [InlineData("A 7-second clip. Ryan speaks", false)]
    [InlineData("Ryan speaks for 3 seconds", false)]
    [InlineData("Ryan carries 4-7 swords", false)]
    [InlineData("00:05–00:07 Ryan speaks", false)]
    public void Interpreted_timing_requires_matching_explicit_evidence(string evidence, bool expected) =>
        Assert.Equal(expected, SceneTimingEvidence.Supports(evidence, new(4000, 7000)));

    [Fact]
    public void Explicit_prompt_timing_is_reviewable_and_applied_as_planned() {
        var w = new SceneWorkspace("w", "Story", DateTimeOffset.UtcNow, [new("ryan", "Ryan", "Character")], []);
        const string prompt = "00:04–00:07 Ryan says hello.";
        var preview = new ScenePromptPreview("shot", ScenePromptReducer.Revision(w), prompt, "Hello", "test",
            new([], [], [], [new("Ryan speaks", ["ryan"], prompt, Timing: new(4000, 7000), Kind: "dialogue", Dialogue: "hello")]), DurationSeconds: 10);
        var applied = ScenePromptReducer.Apply(w, preview);
        Assert.Empty(w.Prompts ?? []);
        var saved = Assert.Single(applied.Prompts![0].TimedEvents!);
        Assert.Equal("planned", saved.Status); Assert.Null(saved.TakeId); Assert.Equal("hello", saved.Dialogue);
    }

    [Fact]
    public void Prompt_without_an_explicit_range_does_not_grow_a_planned_event() {
        var w = new SceneWorkspace("w", "Story", DateTimeOffset.UtcNow, [new("ryan", "Ryan", "Character")], []);
        const string prompt = "Ryan says hello.";
        var preview = new ScenePromptPreview("shot", ScenePromptReducer.Revision(w), prompt, "Hello", "test",
            new([], [], [], [new("Ryan speaks", ["ryan"], prompt)]), DurationSeconds: 10);
        var applied = ScenePromptReducer.Apply(w, preview);
        Assert.Empty(applied.Prompts![0].TimedEvents ?? []);
    }

    [Fact]
    public void Confirmed_dialogue_keeps_the_planned_event_and_story_facts() {
        var planned = Event("plan") with { Kind = "dialogue", Dialogue = "hello" };
        var w = Save(Story(), planned);
        var history = w.History;
        var confirmed = new SceneTimedEvent("spoken", "dialogue", "Measured spoken line", new(4000, 9000), [], "confirmed", "render-key", "Hello my friend");
        w = Save(w, confirmed);
        Assert.Equal(history, w.History);
        Assert.Equal(w.Entities, Story().Entities);
        Assert.Equal("planned", w.Prompts![0].TimedEvents!.Single(e => e.Id == "plan").Status);
        var spoken = w.Prompts[0].TimedEvents!.Single(e => e.Id == "spoken");
        Assert.Equal("confirmed", spoken.Status);
        Assert.Equal("render-key", spoken.TakeId);
        Assert.Equal("Hello my friend", spoken.Dialogue);
    }
}

[Collection("LlmStatic")]
public sealed class SceneTimedEventsHttpTests(SceneStudioWebApplicationFactory factory) : IClassFixture<SceneStudioWebApplicationFactory>
{
    [Fact]
    public async Task Public_contract_saves_searches_rejects_stale_edits_and_deletes() {
        using var client = factory.CreateClient();
        async Task<T> Read<T>(HttpResponseMessage r) { Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync()); return (await r.Content.ReadFromJsonAsync<T>())!; }
        var w = await Read<SceneMemoryWorkspaceResponse>(await client.PostAsJsonAsync("/api/scene-memory/v1/workspaces/connect", new ConnectStoryRequest("Timing", "cynelo", Guid.NewGuid().ToString("N"), "story")));
        var store = factory.Services.GetRequiredService<ISceneMemoryStore>();
        var source = await store.GetAsync(w.Id);
        source = await store.ApplyPromptAsync(w.Id, new("shot", ScenePromptReducer.Revision(source), "Quiet scene", "Quiet", "test", new([], [], [], []), DurationSeconds: 10));
        var path = $"/api/scene-memory/v1/workspaces/{w.Id}";
        var revision = ScenePromptReducer.Revision(source);
        var item = new SceneTimedEvent("sound", "sound", "Bell rings", new(4000, 7000), []);
        var timeline = await Read<SceneTimelineResponse>(await client.PutAsJsonAsync(path + "/shots/shot/events/sound", new SaveSceneTimedEventRequest(revision, item)));
        Assert.Single(timeline.Shots[0].TimedEvents!);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path + "/shots/shot/events/sound", new SaveSceneTimedEventRequest(revision, item))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path + "/shots/shot/events/different", new SaveSceneTimedEventRequest(timeline.Revision, item))).StatusCode);
        var results = await Read<SceneTimedEventResult>(await client.PostAsJsonAsync(path + "/events/search", new SceneTimedEventQuery(Text: "bell", Overlap: new(6000, 8000))));
        Assert.Single(results.Matches);
        var deleted = await Read<SceneTimelineResponse>(await client.SendAsync(new(HttpMethod.Delete, path + "/shots/shot/events/sound") { Content = JsonContent.Create(new PrepareSceneVideoRequest(timeline.Revision)) }));
        Assert.Empty(deleted.Shots[0].TimedEvents!);
    }

    private sealed class FakeCueCritic : ISceneVideoCritic
    {
        public int InspectCalls { get; private set; }

        public Task<SceneContinuityReport> CheckAsync(string prompt, SceneVideoEvidence current, SceneVideoEvidence? previous, CancellationToken ct) =>
            Task.FromResult(new SceneContinuityReport("passed", "ok", []));

        public Task<SceneVisualCueReport> InspectCuesAsync(string prompt, SceneCueFrames cueFrames, string? expectedDialogue, CancellationToken ct)
        {
            InspectCalls++;
            var lipEnd = cueFrames.SpeechFrames is { Count: >= 2 } ? 13.95 : 11.4;
            var lipStart = cueFrames.SpeechFrames is { Count: >= 2 } ? 11.2 : 8.2;
            return Task.FromResult(new SceneVisualCueReport(
                [
                    new(lipStart, lipEnd, "lip-sync", "little fox", "Little fox speaks softly"),
                    new(6.0, 7.5, "action-hit", "moonflower", "Soft piano three notes"),
                ],
                "Observed fox speaking near 8.2s after soft piano notes."));
        }
    }

    [Fact]
    public async Task AnalyzeCues_persists_observed_dialogue_and_action_sfx_into_scene_memory_and_checks_revision()
    {
        using var customFactory = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.AddSingleton<ISceneVideoCritic>(new FakeCueCritic())));
        using var client = customFactory.CreateClient();

        async Task<T> Read<T>(HttpResponseMessage r)
        {
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<T>())!;
        }

        var w = await Read<SceneMemoryWorkspaceResponse>(await client.PostAsJsonAsync(
            "/api/scene-memory/v1/workspaces/connect",
            new ConnectStoryRequest("CueTiming", "cynelo", Guid.NewGuid().ToString("N"), "story-cues")));

        var store = customFactory.Services.GetRequiredService<ISceneMemoryStore>();
        var workspace = await store.GetAsync(w.Id);
        workspace = await store.AddEntityAsync(w.Id, "little fox", "Character");
        var foxId = workspace.Entities.Single().Id;
        workspace = await store.ApplyPromptAsync(w.Id, new(
            "shot-1",
            ScenePromptReducer.Revision(workspace),
            "The fox enters the rooftop garden and whispers, <d>Are you waiting for the moon, too?</d>",
            "Clip 1",
            "test",
            new([], [], [], []),
            DurationSeconds: 15));

        var initialRevision = ScenePromptReducer.Revision(workspace);
        var frames = new AnalyzeShotCueFramesInput(["f1", "f2", "f3"], [0.5, 7.5, 11.5], 15.0);
        var path = $"/api/scene-memory/v1/workspaces/{w.Id}/shots/shot-1/analyze-cues";

        var response = await Read<AnalyzeShotCuesResponse>(await client.PostAsJsonAsync(
            path,
            new AnalyzeShotCuesRequest(initialRevision, frames, TakeId: "rk-take-1")));

        Assert.Equal(1, response.SavedDialogueCount);
        Assert.Equal(1, response.SavedSfxCount);

        var events = response.Timeline.Shots.Single(s => s.Id == "shot-1").TimedEvents!;
        var dlg = Assert.Single(events, e => e.Kind == "dialogue");
        Assert.Equal("confirmed", dlg.Status);
        Assert.Equal("rk-take-1", dlg.TakeId);
        Assert.Equal(8200, dlg.Timing.Start);
        Assert.Equal(11400, dlg.Timing.End);
        Assert.Equal("Are you waiting for the moon, too?", dlg.Dialogue);
        Assert.Contains(foxId, dlg.EntityIds!);

        var sfx = Assert.Single(events, e => e.Kind == "sound");
        Assert.Equal("confirmed", sfx.Status);
        Assert.Equal("rk-take-1", sfx.TakeId);
        Assert.Equal(6000, sfx.Timing.Start);
        Assert.Equal(7500, sfx.Timing.End);
        Assert.Equal("Soft piano three notes", sfx.Description);

        // Stale revision is rejected with 409 Conflict
        var stale = await client.PostAsJsonAsync(
            path,
            new AnalyzeShotCuesRequest(initialRevision, frames, TakeId: "rk-take-1"));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        // Null TakeId stores planned fallback events using updated revision
        var plannedResponse = await Read<AnalyzeShotCuesResponse>(await client.PostAsJsonAsync(
            path,
            new AnalyzeShotCuesRequest(response.Timeline.Revision, frames, TakeId: null)));
        Assert.Equal(1, plannedResponse.SavedDialogueCount);
        Assert.Contains(
            plannedResponse.Timeline.Shots.Single(s => s.Id == "shot-1").TimedEvents!,
            e => e.Kind == "dialogue" && e.Status == "planned" && e.TakeId == null);

        // Acoustic + motion refinement snaps Vision timing to measured audio onset, strips spanning ambience, and replaces stale auto SFX
        var hintedFrames = new AnalyzeShotCueFramesInput(
            ["f1", "f2", "f3"],
            [0.5, 7.5, 11.5],
            15.0,
            AudioEvents: [new(6.45, 7.8, 0.95)],
            VisualMotionWindows: [new(6.3, 8.0, 0.85)]);
        var hintedResponse = await Read<AnalyzeShotCuesResponse>(await client.PostAsJsonAsync(
            path,
            new AnalyzeShotCuesRequest(plannedResponse.Timeline.Revision, hintedFrames, TakeId: "rk-take-1", ExpectedSfx: ["Soft piano three notes"])));
        var hintedSfx = Assert.Single(
            hintedResponse.Timeline.Shots.Single(s => s.Id == "shot-1").TimedEvents!,
            e => e.Kind == "sound" && e.Id.StartsWith("cue-auto-sfx-rk-take-1-", StringComparison.Ordinal));
        Assert.Equal(6450, hintedSfx.Timing.Start);
        Assert.Equal(7800, hintedSfx.Timing.End);
    }

    private sealed class FakeDirectorAudioEngineer : ISceneAudioEngineer
    {
        public readonly List<SceneDirectorClipContext> Calls = [];

        public Task<SceneAudioPlan> PlanAsync(string prompt, string model, CancellationToken ct) =>
            Task.FromResult(new SceneAudioPlan(true, "Warm continuous score"));

        public Task<SceneContinuityReport> ReviewAsync(string prompt, string model, SceneAudioDraft draft, CancellationToken ct) =>
            Task.FromResult(new SceneContinuityReport("passed", "ok", []));

        public Task<SceneClipTimelinePlan?> ArrangeDirectorClipAsync(SceneDirectorClipContext context, string model, CancellationToken ct)
        {
            Calls.Add(context);
            var cues = new List<SceneTimelineCue>();
            if (context.ClipSlot == 1)
            {
                cues.Add(new("audio", 1, 0, 15000, "Warm Dusk Piano", "music", "Gentle dusk piano score", GainDb: -8));
                // Include one banned camera cue to assert deterministic filtering
                cues.Add(new("audio", 2, 1000, 3000, "Establishing shot of the city skyline", "sfx", "Establishing shot of the city skyline"));
                cues.Add(new("audio", 2, 4200, 1500, "SFX: Soft fox footsteps on stone", "sfx", "Soft fox footsteps on stone"));
                cues.Add(new("speech", 1, 11200, 2400, "little fox: Are you waiting for the moon, too?", "speech",
                    "Are you waiting for the moon, too?", "little fox", "af_nicole", "kokoro", 0));
            }
            else
            {
                cues.Add(new("audio", 2, 6000, 2000, "SFX: Moonflower blooms with crystalline chime", "sfx", "Moonflower blooms with crystalline chime"));
                cues.Add(new("speech", 1, 9000, 2600, "little fox: I think the whole garden was waiting.", "speech",
                    "I think the whole garden was waiting.", "little fox", "af_heart", "kokoro", 0));
            }
            return Task.FromResult<SceneClipTimelinePlan?>(new(cues, $"Clip {context.ClipSlot} curated."));
        }
    }

    private sealed class DeterministicTestMusicComposerLlm : ISceneMusicComposerLlm
    {
        public Task<SceneFilmMusicProfile?> ComposeAsync(
            SceneWorkspace workspace,
            IReadOnlyList<SceneMusicClipBeat> allClips,
            IReadOnlyList<SceneMusicClipBeat> coveredClips,
            SceneFilmMusicProfile? existingProfile,
            long rawStartMs,
            long rawDurMs,
            long totalFilmMs,
            bool explicitRange,
            bool isFullFilmSpan,
            string? direction,
            string model,
            CancellationToken ct) => Task.FromResult<SceneFilmMusicProfile?>(null);
    }

    [Fact]
    public async Task DirectorAudio_curates_audible_foley_filters_camera_prose_maintains_voice_continuity_and_saves_to_scene_memory()
    {
        var fakeAudio = new FakeDirectorAudioEngineer();
        using var customFactory = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.AddSingleton<ISceneVideoCritic>(new FakeCueCritic());
            services.AddSingleton<ISceneAudioEngineer>(fakeAudio);
            services.AddSingleton<ISceneMusicComposerLlm>(new DeterministicTestMusicComposerLlm());
        }));
        using var client = customFactory.CreateClient();

        async Task<T> Read<T>(HttpResponseMessage r)
        {
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<T>())!;
        }

        var w = await Read<SceneMemoryWorkspaceResponse>(await client.PostAsJsonAsync(
            "/api/scene-memory/v1/workspaces/connect",
            new ConnectStoryRequest("DirectorStory", "cynelo", Guid.NewGuid().ToString("N"), "story-director")));

        var store = customFactory.Services.GetRequiredService<ISceneMemoryStore>();
        var ws = await store.GetAsync(w.Id);
        ws = await store.AddEntityAsync(w.Id, "little fox", "Character");
        ws = await store.ApplyPromptAsync(w.Id, new(
            "shot-1", ScenePromptReducer.Revision(ws),
            "Establishing skyline glide. Fox walks softly and whispers <d>Are you waiting for the moon, too?</d>",
            "Clip 1", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(w.Id, new(
            "shot-2", ScenePromptReducer.Revision(ws),
            "Moonflower blooms with crystalline chime. <d>I think the whole garden was waiting.</d>",
            "Clip 2", "test", new([], [], [], []), DurationSeconds: 15));

        var rev = ScenePromptReducer.Revision(ws);
        var result = await Read<DirectorAudioResponse>(await client.PostAsJsonAsync(
            $"/api/scene-memory/v1/workspaces/{w.Id}/director-audio",
            new DirectorAudioRequest(
                ExpectedRevision: rev,
                Mode: "all",
                DirectorNote: "Keep whisper gentle and chime bright",
                MusicAvailable: true,
                Clips:
                [
                    new(1, "shot-1", "take-1", 15.0,
                        CueFrames: new(["f1", "f2"], [1.0, 11.2], 15.0, AudioEvents: [new(4.1, 5.4, 0.9), new(11.32, 11.5, 0.9)]),
                        MeasuredSpeechStartSeconds: 11.24, MeasuredSpeechEndSeconds: 13.1,
                        MeasuredSpeechTranscript: "Are you waiting for the moon, too?"),
                    new(2, "shot-2", "take-2", 15.0,
                        CueFrames: new(["f3", "f4"], [2.0, 9.0], 15.0, AudioEvents: [new(6.3, 8.2, 0.95)]),
                        MeasuredSpeechStartSeconds: 9.0, MeasuredSpeechEndSeconds: 11.4,
                        MeasuredSpeechTranscript: "I think the whole garden was waiting."),
                ])));

        Assert.Equal("all", result.Mode);
        Assert.Equal(2, fakeAudio.Calls.Count);
        // Voice consistency + unified film-wide music context propagated from Music Composer to all clips
        Assert.Equal("af_nicole", fakeAudio.Calls[1].AssignedSpeakerVoices["little fox"]);
        Assert.False(string.IsNullOrWhiteSpace(fakeAudio.Calls[0].PreviousMusicDescription));
        Assert.Equal(fakeAudio.Calls[0].PreviousMusicDescription, fakeAudio.Calls[1].PreviousMusicDescription);
        var unifiedMusic = Assert.Single(result.Cues, c => c.Kind == "music");
        Assert.Equal(0, unifiedMusic.ClipSlot);
        Assert.Equal(30000, unifiedMusic.DurationMs);
        // Camera-only cue was filtered out deterministically
        Assert.DoesNotContain(result.Cues, c => c.Prompt.Contains("Establishing shot", StringComparison.OrdinalIgnoreCase));
        // Discrete SFX snapped to measured audio onset (4.10s / 6.30s)
        var nonSpeechHits = Assert.Single(fakeAudio.Calls[0].AudioEvents!);
        Assert.Equal(4.1, nonSpeechHits.StartSeconds);
        var clip2Sfx = Assert.Single(result.Cues, c => c.ClipSlot == 2 && c.Kind == "sfx");
        Assert.Equal(6300, clip2Sfx.ClipLocalStartMs);
        // Voice continuity enforced on Clip 2 output even if fake suggested af_heart
        var clip2Speech = Assert.Single(result.Cues, c => c.ClipSlot == 2 && c.TrackKind == "speech");
        Assert.Equal("af_nicole", clip2Speech.Voice);
        Assert.Equal("shot-1", clip2Speech.SpeechTransition?.FromShotId);
        Assert.Equal("af_nicole", clip2Speech.SpeechTransition?.PreviousVoice);
        Assert.Equal("af_nicole", Assert.Single(fakeAudio.Calls[1].PreviousSpeech!).Voice);
        // Confirmed events persisted cleanly in Scene Memory
        var shot2Events = result.Timeline.Shots.Single(s => s.Id == "shot-2").TimedEvents!;
        var dialogue = Assert.Single(shot2Events, e => e.Kind == "dialogue" && e.Status == "confirmed");
        Assert.Equal(clip2Speech.SpeechTransition, Assert.Single(dialogue.SpeechTransitions!));
        Assert.Contains(shot2Events, e => e.Kind == "sound" && e.Timing.Start == 6300 && e.Status == "confirmed");
    }

    [Fact]
    public async Task DirectorAudio_speech_mode_skips_silent_clips_and_skips_vision_when_whisper_matches_canonical()
    {
        var fakeCritic = new FakeCueCritic();
        var fakeAudio = new FakeDirectorAudioEngineer();
        using var customFactory = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.AddSingleton<ISceneVideoCritic>(fakeCritic);
            services.AddSingleton<ISceneAudioEngineer>(fakeAudio);
        }));
        using var client = customFactory.CreateClient();

        async Task<T> Read<T>(HttpResponseMessage r)
        {
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<T>())!;
        }

        var w = await Read<SceneMemoryWorkspaceResponse>(await client.PostAsJsonAsync(
            "/api/scene-memory/v1/workspaces/connect",
            new ConnectStoryRequest("DirectorSpeechFastPath", "cynelo", Guid.NewGuid().ToString("N"), "story-speech-fast")));

        var store = customFactory.Services.GetRequiredService<ISceneMemoryStore>();
        var ws = await store.GetAsync(w.Id);
        ws = await store.AddEntityAsync(w.Id, "little fox", "Character");
        ws = await store.ApplyPromptAsync(w.Id, new(
            "shot-1", ScenePromptReducer.Revision(ws),
            "Fox whispers, <d>Are you waiting for the moon, too?</d>",
            "Clip 1", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(w.Id, new(
            "shot-3", ScenePromptReducer.Revision(ws),
            "Camera zooms silently towards the bright moon.",
            "Clip 3", "test", new([], [], [], []), DurationSeconds: 5));

        var rev = ScenePromptReducer.Revision(ws);
        var result = await Read<DirectorAudioResponse>(await client.PostAsJsonAsync(
            $"/api/scene-memory/v1/workspaces/{w.Id}/director-audio",
            new DirectorAudioRequest(
                ExpectedRevision: rev,
                Mode: "speech",
                DirectorNote: null,
                MusicAvailable: true,
                Clips:
                [
                    new(1, "shot-1", "take-1", 15.0,
                        CueFrames: new(["f1"], [11.2], 15.0),
                        MeasuredSpeechStartSeconds: 11.24, MeasuredSpeechEndSeconds: 13.76,
                        MeasuredSpeechTranscript: "Are you waiting for the moon, too?"),
                    new(2, "shot-3", "take-3", 5.0,
                        CueFrames: null,
                        MeasuredSpeechStartSeconds: null, MeasuredSpeechEndSeconds: null,
                        MeasuredSpeechTranscript: null),
                ])));

        Assert.Equal("speech", result.Mode);
        // Vision critic skipped when Whisper verbatim matches canonical dialogue, and silent Clip 3 skipped completely
        Assert.Equal(0, fakeCritic.InspectCalls);
        var audioCall = Assert.Single(fakeAudio.Calls);
        Assert.Equal(1, audioCall.ClipSlot);
        Assert.NotNull(audioCall.MeasuredSpeech);
        var speechCue = Assert.Single(result.Cues);
        Assert.Equal("speech", speechCue.TrackKind);
        Assert.Equal(11_200, speechCue.ClipLocalStartMs);

        Assert.False(string.IsNullOrWhiteSpace(result.TraceRunId));
        var trace = await Read<DirectorAudioTraceSnapshot>(await client.GetAsync(
            $"/api/scene-memory/v1/director-audio/traces/{result.TraceRunId}"));
        Assert.Equal("completed", trace.Status);
        Assert.Empty(trace.ActiveCalls);
        Assert.Contains(trace.Events, e => e.Route?.From == "Director" && e.Route.To == "Visual critic" && e.Route.Outcome == "skipped");
        Assert.Contains(trace.Events, e => e.Route?.From == "Audio Engineer" && e.Route.To == "Ollama");
        Assert.Contains(trace.Events, e => e.Route?.From == "Director" && e.Route.To == "Scene Memory" && e.Route.Outcome == "started");
    }

    [Fact]
    public async Task DirectorAudio_extends_speech_end_from_dense_speech_frames_and_acoustic_tail()
    {
        var fakeCritic = new FakeCueCritic();
        var fakeAudio = new FakeDirectorAudioEngineer();
        using var customFactory = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.AddSingleton<ISceneVideoCritic>(fakeCritic);
            services.AddSingleton<ISceneAudioEngineer>(fakeAudio);
        }));
        using var client = customFactory.CreateClient();

        async Task<T> Read<T>(HttpResponseMessage r)
        {
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<T>())!;
        }

        var w = await Read<SceneMemoryWorkspaceResponse>(await client.PostAsJsonAsync(
            "/api/scene-memory/v1/workspaces/connect",
            new ConnectStoryRequest("DirectorSpeechTail", "cynelo", Guid.NewGuid().ToString("N"), "story-speech-tail")));

        var store = customFactory.Services.GetRequiredService<ISceneMemoryStore>();
        var ws = await store.GetAsync(w.Id);
        ws = await store.AddEntityAsync(w.Id, "little fox", "Character");
        ws = await store.ApplyPromptAsync(w.Id, new(
            "shot-1", ScenePromptReducer.Revision(ws),
            "Fox whispers quietly, <d>Are you waiting for the moon, too?</d>",
            "Clip 1", "test", new([], [], [], []), DurationSeconds: 15));

        var rev = ScenePromptReducer.Revision(ws);
        var result = await Read<DirectorAudioResponse>(await client.PostAsJsonAsync(
            $"/api/scene-memory/v1/workspaces/{w.Id}/director-audio",
            new DirectorAudioRequest(
                ExpectedRevision: rev,
                Mode: "speech",
                DirectorNote: null,
                MusicAvailable: false,
                Clips:
                [
                    new(1, "shot-1", "take-1", 15.0,
                        CueFrames: new(
                            ["f1"], [11.2], 15.0,
                            SpeechFrames: ["sf1", "sf2", "sf3"],
                            SpeechSeconds: [11.0, 12.5, 14.0],
                            SpeechTailEndSeconds: 13.40),
                        MeasuredSpeechStartSeconds: 11.24,
                        MeasuredSpeechEndSeconds: 12.30,
                        MeasuredSpeechTranscript: "Are you waiting for the moon, too?"),
                ])));

        Assert.Equal(1, fakeCritic.InspectCalls);
        var audioCall = Assert.Single(fakeAudio.Calls);
        var measured = Assert.Single(audioCall.MeasuredSpeech!.Words!);
        Assert.Equal(11.24, measured.StartSeconds, 2);
        Assert.Equal(13.95, measured.EndSeconds, 2);

        var speechCue = Assert.Single(result.Cues);
        Assert.Equal(11_200, speechCue.ClipLocalStartMs);
        Assert.Equal(2_750, speechCue.DurationMs); // 11_200 -> 13_950 extended past fake 2400ms
        Assert.Contains(result.Clips[0].AgentSteps, s => s.Contains("Extended speech end 12.30s -> 13.95s", StringComparison.Ordinal));
    }

    private sealed class PartialSfxFakeAudioEngineer : ISceneAudioEngineer
    {
        public Task<SceneAudioPlan> PlanAsync(string prompt, string model, CancellationToken ct) =>
            Task.FromResult(new SceneAudioPlan(false, "ok"));

        public Task<SceneContinuityReport> ReviewAsync(string prompt, string model, SceneAudioDraft draft, CancellationToken ct) =>
            Task.FromResult(new SceneContinuityReport("passed", "ok", []));

        public Task<SceneClipTimelinePlan?> ArrangeDirectorClipAsync(SceneDirectorClipContext context, string model, CancellationToken ct)
        {
            // Simulate LLM returning SFX for Clips 1 and 3 while omitting SFX for Clip 2, plus emitting a banned silent mouth cue.
            if (context.ClipSlot == 2)
                return Task.FromResult<SceneClipTimelinePlan?>(new(
                [
                    new("audio", 2, 1000, 1800, "SFX: The fox's mouth movements corresponding to the spoken words", "sfx", "The fox's mouth movements corresponding to the spoken words"),
                ], "Clip 2 arranged."));
            return Task.FromResult<SceneClipTimelinePlan?>(new(
            [
                new("audio", 2, 1200, 1600, "SFX: Soft fox footsteps on stone", "sfx", "Soft fox footsteps on stone"),
            ], $"Clip {context.ClipSlot} arranged."));
        }
    }

    private sealed class SilentVisualFilteringCritic : ISceneVideoCritic
    {
        public Task<SceneContinuityReport> CheckAsync(string prompt, SceneVideoEvidence current, SceneVideoEvidence? previous, CancellationToken ct) =>
            Task.FromResult(new SceneContinuityReport("passed", "ok", []));

        public Task<SceneVisualCueReport> InspectCuesAsync(string prompt, SceneCueFrames cueFrames, string? expectedDialogue, CancellationToken ct) =>
            Task.FromResult(new SceneVisualCueReport(
            [
                new(2.0, 3.8, "action-hit", "fox", "Fox's mouth movements corresponding to the spoken words"),
                new(4.2, 6.0, "action-hit", "droplet", "Silver water droplet plinking off wet leaf"),
            ], "Observed cues."));
    }

    [Fact]
    public async Task DirectorAudio_recovers_missing_clip_sfx_on_first_run_filters_silent_visuals_and_applies_volume_hierarchy()
    {
        using var customFactory = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.AddSingleton<ISceneVideoCritic>(new SilentVisualFilteringCritic());
            services.AddSingleton<ISceneAudioEngineer>(new PartialSfxFakeAudioEngineer());
            services.AddSingleton<ISceneMusicComposerLlm>(new DeterministicTestMusicComposerLlm());
        }));
        using var client = customFactory.CreateClient();

        async Task<T> Read<T>(HttpResponseMessage r)
        {
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<T>())!;
        }

        var w = await Read<SceneMemoryWorkspaceResponse>(await client.PostAsJsonAsync(
            "/api/scene-memory/v1/workspaces/connect",
            new ConnectStoryRequest("DirectorSfxReliability", "cynelo", Guid.NewGuid().ToString("N"), "story-sfx-rel")));

        var store = customFactory.Services.GetRequiredService<ISceneMemoryStore>();
        var ws = await store.GetAsync(w.Id);
        ws = await store.AddEntityAsync(w.Id, "little fox", "Character");
        ws = await store.ApplyPromptAsync(w.Id, new("shot-1", ScenePromptReducer.Revision(ws), "Fox walks gently on stone.", "Clip 1", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(w.Id, new("shot-2", ScenePromptReducer.Revision(ws), "Breeze rolls a silver droplet off a leaf. <d>Hello garden.</d>", "Clip 2", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(w.Id, new("shot-3", ScenePromptReducer.Revision(ws), "Moonflower chime fades softly.", "Clip 3", "test", new([], [], [], []), DurationSeconds: 10));

        var result = await Read<DirectorAudioResponse>(await client.PostAsJsonAsync(
            $"/api/scene-memory/v1/workspaces/{w.Id}/director-audio",
            new DirectorAudioRequest(
                ExpectedRevision: ScenePromptReducer.Revision(ws),
                Mode: "all",
                MusicAvailable: true,
                Clips:
                [
                    new(1, "shot-1", "t1", 15.0, CueFrames: new(["f1", "f2"], [1.0, 5.0], 15.0)),
                    new(2, "shot-2", "t2", 15.0, CueFrames: new(["f3", "f4"], [2.0, 6.0], 15.0, AudioEvents: [new(4.1, 5.5, 0.9)]),
                        ExpectedSfx: ["Silver droplet plinking off wet leaf"]),
                    new(3, "shot-3", "t3", 10.0, CueFrames: new(["f5", "f6"], [1.0, 4.0], 10.0)),
                ])));

        Assert.DoesNotContain(result.Cues, c => c.Prompt.Contains("mouth movements", StringComparison.OrdinalIgnoreCase));
        var clip2Sfx = Assert.Single(result.Cues, c => c.ClipSlot == 2 && c.Kind == "sfx");
        Assert.Contains("droplet", clip2Sfx.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(-3.5, clip2Sfx.GainDb, 2);
        var clip2Amb = Assert.Single(result.Cues, c => c.ClipSlot == 2 && c.Kind == "ambience");
        Assert.Equal(-11.0, clip2Amb.GainDb, 2);
    }

    private sealed class HallucinatedNoneSpeechAudioEngineer : ISceneAudioEngineer
    {
        public Task<SceneAudioPlan> PlanAsync(string prompt, string model, CancellationToken ct) =>
            Task.FromResult(new SceneAudioPlan(false, "ok"));

        public Task<SceneContinuityReport> ReviewAsync(string prompt, string model, SceneAudioDraft draft, CancellationToken ct) =>
            Task.FromResult(new SceneContinuityReport("passed", "ok", []));

        public Task<SceneClipTimelinePlan?> ArrangeDirectorClipAsync(SceneDirectorClipContext context, string model, CancellationToken ct) =>
            Task.FromResult<SceneClipTimelinePlan?>(new(
            [
                new("speech", 1, 0, 15000, "Baker: None", "speech", "None", "Baker"),
                new("speech", 2, 0, 15000, "Baker: None", "speech", "None", "Baker"),
                new("speech", 3, 0, 15000, "Baker: None", "speech", "No dialogue", "Baker"),
                new("audio", 3, 250, 1000, "Ambience: Soft oven hum", "ambience", "Continuous soft oven hum and metal wheel sounds"),
                new("audio", 2, 9650, 500, "SFX: Metal wheels", "sfx", "Metal wheels squeaking softly as the rack is rolled out"),
            ], "Clip arranged with ambience and SFX."));
    }

    [Fact]
    public async Task DirectorAudio_strips_hallucinated_placeholder_speech_tracks_on_silent_clips_and_cleans_stale_none_dialogue()
    {
        using var customFactory = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.AddSingleton<ISceneAudioEngineer>(new HallucinatedNoneSpeechAudioEngineer());
        }));
        using var client = customFactory.CreateClient();

        async Task<T> Read<T>(HttpResponseMessage r)
        {
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<T>())!;
        }

        var w = await Read<SceneMemoryWorkspaceResponse>(await client.PostAsJsonAsync(
            "/api/scene-memory/v1/workspaces/connect",
            new ConnectStoryRequest("Bread2DoorSilentClip", "cynelo", Guid.NewGuid().ToString("N"), "story-bread-silent")));

        var store = customFactory.Services.GetRequiredService<ISceneMemoryStore>();
        var ws = await store.GetAsync(w.Id);
        ws = await store.AddEntityAsync(w.Id, "Baker", "Character");
        ws = await store.ApplyPromptAsync(w.Id, new(
            "shot-1",
            ScenePromptReducer.Revision(ws),
            "Baker rolls the rack out of the oven. Open with metal wheels and a soft oven hum. Use no spoken dialogue.",
            "Clip 1",
            "test",
            new([], [], [], []),
            DurationSeconds: 15));
        // Seed a stale placeholder dialogue event from a prior buggy run to confirm self-healing cleanup.
        ws = await store.SaveTimedEventAsync(
            w.Id,
            "shot-1",
            ScenePromptReducer.Revision(ws),
            new SceneTimedEvent("cue-auto-dlg-t1", "dialogue", "Baker speaks", new SceneTimeRange(0, 15000), [], "confirmed", "t1", Dialogue: "None"));

        var result = await Read<DirectorAudioResponse>(await client.PostAsJsonAsync(
            $"/api/scene-memory/v1/workspaces/{w.Id}/director-audio",
            new DirectorAudioRequest(
                ExpectedRevision: ScenePromptReducer.Revision(ws),
                Mode: "all",
                MusicAvailable: false,
                Clips:
                [
                    new(1, "shot-1", "t1", 15.0,
                        ExpectedDialogue: "None",
                        ExpectedSfx: ["Continuous soft oven hum", "Metal wheels squeaking softly"]),
                ])));

        Assert.DoesNotContain(result.Cues, c => c.TrackKind == "speech");
        Assert.Equal(2, result.Cues.Count);
        Assert.Single(result.Cues, c => c.Kind == "ambience");
        Assert.Single(result.Cues, c => c.Kind == "sfx");

        var afterWs = await store.GetAsync(w.Id);
        var shotAfter = Assert.Single(afterWs.Prompts!);
        Assert.DoesNotContain(shotAfter.TimedEvents ?? [], e => string.Equals(e.Kind, "dialogue", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MusicComposer_creates_saves_and_reuses_unified_60s_film_soundtrack_in_scene_memory()
    {
        using var customFactory = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.AddSingleton<ISceneMusicComposerLlm>(new DeterministicTestMusicComposerLlm());
        }));
        using var client = customFactory.CreateClient();

        async Task<T> Read<T>(HttpResponseMessage r)
        {
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<T>())!;
        }

        var w = await Read<SceneMemoryWorkspaceResponse>(await client.PostAsJsonAsync(
            "/api/scene-memory/v1/workspaces/connect",
            new ConnectStoryRequest("Bread2DoorMusicUnified", "cynelo", Guid.NewGuid().ToString("N"), "story-bread-music")));

        var store = customFactory.Services.GetRequiredService<ISceneMemoryStore>();
        var ws = await store.GetAsync(w.Id);
        ws = await store.AddEntityAsync(w.Id, "Baker", "Character");
        ws = await store.AddEntityAsync(w.Id, "Sourdough", "Object");
        ws = await store.ApplyPromptAsync(w.Id, new("shot-1", ScenePromptReducer.Revision(ws),
            "Start close at rack height as Baker rolls the rack out. Open with metal wheels and a soft oven hum. Leave the first two seconds free of music.",
            "Clip 1", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(w.Id, new("shot-2", ScenePromptReducer.Revision(ws),
            "Baker lifts the Sourdough to the oak counter. Bring in a quiet, warm instrumental bed with no vocals.",
            "Clip 2", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(w.Id, new("shot-3", ScenePromptReducer.Revision(ws),
            "Buyer checks their phone by the window and enters the bakery with warm daylight.",
            "Clip 3", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(w.Id, new("shot-4", ScenePromptReducer.Revision(ws),
            "Baker hands the Sourdough in a kraft bag to Buyer. Hold end card and let the music resolve gently.",
            "Clip 4", "test", new([], [], [], []), DurationSeconds: 15));

        List<ComposeFilmMusicClipInput> fourClips =
        [
            new(1, "shot-1", "Clip 1", 15.0),
            new(2, "shot-2", "Clip 2", 15.0),
            new(3, "shot-3", "Clip 3", 15.0),
            new(4, "shot-4", "Clip 4", 15.0),
        ];

        // 1) First call: no film music exists in Scene Memory yet -> Music Composer creates & saves it.
        var first = await Read<ComposeFilmMusicResponse>(await client.PostAsJsonAsync(
            $"/api/scene-memory/v1/workspaces/{w.Id}/music/compose",
            new ComposeFilmMusicRequest(
                ExpectedRevision: ScenePromptReducer.Revision(ws),
                Clips: fourClips,
                StartMs: 0,
                DurationMs: 60_000,
                UpdateSceneMemory: true)));

        Assert.True(first.CreatedInSceneMemory);
        Assert.True(first.SavedToSceneMemory);
        Assert.Equal([1, 2, 3, 4], first.CoveredClipSlots);
        Assert.Equal(0, first.Cue.ClipSlot); // 0 = unified film-spanning cue
        Assert.Equal("audio", first.Cue.TrackKind);
        Assert.Equal(1, first.Cue.TrackIndex);
        Assert.Equal("music", first.Cue.Kind);
        Assert.Equal("acestep", first.Cue.Model);
        // Honored "Leave the first two seconds free of music"
        Assert.Equal(2_000, first.Cue.ClipLocalStartMs);
        Assert.Equal(58_000, first.Cue.DurationMs);
        Assert.Contains("instrumental", first.Cue.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(first.Profile);

        // Verify Scene Memory persisted it and projects it on GET /timeline.
        var timeline = await Read<SceneTimelineResponse>(await client.GetAsync($"/api/scene-memory/v1/workspaces/{w.Id}/timeline"));
        Assert.NotNull(timeline.FilmMusic);
        Assert.Equal(first.Profile.MusicPrompt, timeline.FilmMusic!.MusicPrompt);
        Assert.Equal(2_000, timeline.FilmMusic.StartMs);
        Assert.Equal(58_000, timeline.FilmMusic.DurationMs);

        // 2) Second call with no new direction: reuses saved Scene Memory music without rewriting.
        var second = await Read<ComposeFilmMusicResponse>(await client.PostAsJsonAsync(
            $"/api/scene-memory/v1/workspaces/{w.Id}/music/compose",
            new ComposeFilmMusicRequest(
                ExpectedRevision: timeline.Revision,
                Clips: fourClips,
                StartMs: 0,
                DurationMs: 60_000,
                UpdateSceneMemory: false)));

        Assert.False(second.CreatedInSceneMemory);
        Assert.False(second.SavedToSceneMemory);
        Assert.Equal(first.Profile.MusicPrompt, second.Cue.Prompt);
        Assert.Equal([1, 2, 3, 4], second.CoveredClipSlots);

        // 3) Third call covering Clips 2-3 (30s) with explicit new direction updates Scene Memory.
        var third = await Read<ComposeFilmMusicResponse>(await client.PostAsJsonAsync(
            $"/api/scene-memory/v1/workspaces/{w.Id}/music/compose",
            new ComposeFilmMusicRequest(
                ExpectedRevision: second.Timeline.Revision,
                Clips: fourClips,
                StartMs: 15_000,
                DurationMs: 30_000,
                Direction: "Warm acoustic cello and soft felt piano, intimate morning feel",
                UpdateSceneMemory: true)));

        Assert.False(third.CreatedInSceneMemory);
        Assert.True(third.SavedToSceneMemory);
        Assert.Equal([2, 3], third.CoveredClipSlots);
        Assert.Equal(0, third.Cue.ClipSlot);
        Assert.Equal(15_000, third.Cue.ClipLocalStartMs);
        Assert.Equal(30_000, third.Cue.DurationMs);
        Assert.Contains("cello", third.Cue.Prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DirectorAudio_music_and_all_modes_emit_single_unified_music_cue_and_save_to_scene_memory()
    {
        using var customFactory = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.AddSingleton<ISceneMusicComposerLlm>(new DeterministicTestMusicComposerLlm());
            services.AddSingleton<ISceneAudioEngineer>(new FakeDirectorAudioEngineer());
        }));
        using var client = customFactory.CreateClient();

        async Task<T> Read<T>(HttpResponseMessage r)
        {
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<T>())!;
        }

        var w = await Read<SceneMemoryWorkspaceResponse>(await client.PostAsJsonAsync(
            "/api/scene-memory/v1/workspaces/connect",
            new ConnectStoryRequest("DirectorUnifiedMusic", "cynelo", Guid.NewGuid().ToString("N"), "story-dir-music")));

        var store = customFactory.Services.GetRequiredService<ISceneMemoryStore>();
        var ws = await store.GetAsync(w.Id);
        ws = await store.ApplyPromptAsync(w.Id, new("shot-1", ScenePromptReducer.Revision(ws), "Warm morning bakery opening.", "Clip 1", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(w.Id, new("shot-2", ScenePromptReducer.Revision(ws), "Golden sourdough loaf cools on oak table.", "Clip 2", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(w.Id, new("shot-3", ScenePromptReducer.Revision(ws), "Customer enters the sunny bakery.", "Clip 3", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(w.Id, new("shot-4", ScenePromptReducer.Revision(ws), "Baker hands over the kraft bag with a smile.", "Clip 4", "test", new([], [], [], []), DurationSeconds: 15));

        List<DirectorAudioClipInput> clips =
        [
            new(1, "shot-1", "t1", 15.0),
            new(2, "shot-2", "t2", 15.0),
            new(3, "shot-3", "t3", 15.0),
            new(4, "shot-4", "t4", 15.0),
        ];

        // Mode = "music" dispatches Music Composer once and persists Film Soundtrack to Scene Memory.
        var musicOnly = await Read<DirectorAudioResponse>(await client.PostAsJsonAsync(
            $"/api/scene-memory/v1/workspaces/{w.Id}/director-audio",
            new DirectorAudioRequest(
                ExpectedRevision: ScenePromptReducer.Revision(ws),
                Mode: "music",
                MusicAvailable: true,
                Clips: clips)));

        var unifiedCue = Assert.Single(musicOnly.Cues);
        Assert.Equal(0, unifiedCue.ClipSlot);
        Assert.Equal("music", unifiedCue.Kind);
        Assert.Equal(1, unifiedCue.TrackIndex);
        Assert.Equal(60_000, unifiedCue.DurationMs);

        var wsAfterMusic = await store.GetAsync(w.Id);
        Assert.NotNull(SceneMusicMemory.Read(wsAfterMusic));

        // Mode = "all" still emits ONLY ONE unified music cue (never 4 separate per-clip music cues).
        var allAudio = await Read<DirectorAudioResponse>(await client.PostAsJsonAsync(
            $"/api/scene-memory/v1/workspaces/{w.Id}/director-audio",
            new DirectorAudioRequest(
                ExpectedRevision: ScenePromptReducer.Revision(wsAfterMusic),
                Mode: "all",
                MusicAvailable: true,
                Clips: clips)));

        var musicCuesInAll = allAudio.Cues.Where(c => c.Kind == "music").ToList();
        var singleAllMusic = Assert.Single(musicCuesInAll);
        Assert.Equal(0, singleAllMusic.ClipSlot);
        Assert.Equal(60_000, singleAllMusic.DurationMs);

        // A recut can lengthen the film without changing the approved theme.
        var recut = clips.Select(c => c with { DurationSeconds = 18.0 }).ToArray();
        var longer = await Read<DirectorAudioResponse>(await client.PostAsJsonAsync(
            $"/api/scene-memory/v1/workspaces/{w.Id}/director-audio",
            new DirectorAudioRequest(allAudio.Timeline.Revision, "music", recut, MusicAvailable: true)));
        Assert.Equal(72_000, Assert.Single(longer.Cues).DurationMs);
        Assert.Equal(72_000, longer.Timeline.FilmMusic!.DurationMs);
        Assert.Equal(unifiedCue.Prompt, longer.Cues[0].Prompt);
    }

    [Fact]
    public async Task AiFixPlanner_film_music_prompt_plans_scene_memory_update_and_unified_music_generation()
    {
        using var client = factory.CreateClient();
        var connectResp = await client.PostAsJsonAsync(
            "/api/scene-memory/v1/workspaces/connect",
            new ConnectStoryRequest("Bread2DoorAiFixMusic", "cynelo", Guid.NewGuid().ToString("N"), "story-aifix-music"));
        Assert.True(connectResp.IsSuccessStatusCode, await connectResp.Content.ReadAsStringAsync());
        var w = (await connectResp.Content.ReadFromJsonAsync<SceneMemoryWorkspaceResponse>())!;

        var store = factory.Services.GetRequiredService<ISceneMemoryStore>();
        var ws = await store.GetAsync(w.Id);
        ws = await store.ApplyPromptAsync(ws.Id, new("s1", ScenePromptReducer.Revision(ws), "Oven opens", "Clip 1", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(ws.Id, new("s2", ScenePromptReducer.Revision(ws), "Loaf cools", "Clip 2", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(ws.Id, new("s3", ScenePromptReducer.Revision(ws), "Buyer walks in", "Clip 3", "test", new([], [], [], []), DurationSeconds: 15));
        ws = await store.ApplyPromptAsync(ws.Id, new("s4", ScenePromptReducer.Revision(ws), "Handoff", "Clip 4", "test", new([], [], [], []), DurationSeconds: 15));

        var plan = await SceneAiFixPlanner.PlanAsync(
            ws,
            new AiFixPlanRequest(
                Instruction: "Update the film-wide music to a warm fingerpicked acoustic guitar and soft piano bed, instrumental only, and generate a new soundtrack"),
            clients: null,
            defaultModel: "qwen3:8b",
            CancellationToken.None);

        var smEdit = Assert.Single(plan.SceneMemoryEdits, e => e.Action == "update-film-music");
        Assert.Contains("guitar", smEdit.NewPrompt ?? smEdit.Summary, StringComparison.OrdinalIgnoreCase);

        var genMusic = Assert.Single(plan.TimelineActions, a => a.Action == "generate-music");
        Assert.Equal(0, genMusic.StartMs);
        Assert.Equal(60_000, genMusic.DurationMs);
    }
}
