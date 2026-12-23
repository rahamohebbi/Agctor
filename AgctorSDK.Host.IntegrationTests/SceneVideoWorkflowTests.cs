using System.Text.Json;
using AgctorSDK.Core.Adapters;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.Scenarios;
using AgctorSDK.Host.Services.VideoWorkflow;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed partial class SceneVideoWorkflowTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), "agctor-video-test-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteAgentRunStore runs;
    private readonly SqliteSceneMemoryStore memory;
    private readonly Planner planner = new();
    private readonly Interpreter interpreter = new();
    private readonly Renderer renderer = new();
    private readonly Monitor options = new();
    public SceneVideoWorkflowTests()
    { Directory.CreateDirectory(dir); runs = new(Path.Combine(dir, "runs.db")); memory = new(Path.Combine(dir, "scene.db")); }
    private SceneVideoLoop Loop() => new(runs, memory, planner, interpreter, renderer, options, NullLogger<SceneVideoLoop>.Instance, production: production, critic: critic, audio: audio);
    private async Task<AgentRun> Create(bool review = false, int seconds = 31)
    {
        var workspace = await memory.CreateAsync("Test sequence");
        return await runs.CreateAsync(new() { RequestId = Guid.NewGuid().ToString(), RequestHash = "same", WorkspaceId = workspace.Id,
            Workflow = "scene-video", ScenarioId = "scene-video-chain", State = JsonSerializer.SerializeToElement(new SceneVideoState {
                Input = new("test", workspace.Id, "A traveller crosses a bridge and arrives home.", seconds, 15, ReviewPlan: review),
                WorkspaceRevision = ScenePromptReducer.Revision(workspace), Model = "fake" }) });
    }
    private async Task<AgentRun> Tick(string id)
    {
        var lease = await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors); Assert.NotNull(lease);
        Assert.Equal(id, lease.Run.Id); await Loop().StepAsync(lease, default);
        return (await runs.GetAsync(id))!;
    }
    private async Task<AgentRun> DialoguePlan(string? draft, int seconds = 30)
    {
        var run = await Create(review: true, seconds: seconds);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.Input = state.Input with { Prompt = "Title: \"Beyond Five Seconds\". Narrator: \"Someone answered.\"" };
        state.SpeechReviewEnabled = true;
        state.ExpectedSpeechLanguage = "en";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "setup", "Ready");
        planner.Spoken = draft;
        return await Tick(run.Id);
    }

    [Fact]
    public async Task Original_rechecks_a_stale_tag_capture_and_keeps_only_a_matching_draft()
    {
        const string tag = "<d>[English] Did my scarf just chirp?</d>";
        const string source = "Speak only dialogue in <d> tags.\nCamera pushes in.\n" + tag;
        var state = SceneVideoLoop.State(await DialoguePlan(null));
        state.Input = state.Input with { Prompt = source };
        string[] broken = ["tags.\nCamera pushes in.\n<d>[English] Did my scarf just chirp?"];
        var saved = new SceneDialogueReview(broken, ["Did my scarf just chirp?"], [tag, "Wide shot."]);
        state.DialogueReview = saved;
        Assert.True(saved.Apply(state, new("question", "original", null)));
        Assert.Equal("Did my scarf just chirp?", Assert.Single(state.DialogueReview!.Requested));
        Assert.Null(SceneDialogueReview.Check(state, state.DialogueReview.Prompts, [15, 15]));
        Assert.False(state.PlanReviewed);

        state.DialogueReview = saved with { Prompts = ["<d>Different words.</d>", "Wide shot."] };
        Assert.True(state.DialogueReview.Apply(state, new("question", "original", null)));
        Assert.Null(state.DialogueReview);
        Assert.Equal("Did my scarf just chirp?", Assert.Single(SceneDialogueReview.LockedLines(state)!));
        Assert.Empty(renderer.Requests);
    }

    [Fact]
    public async Task Six_shot_repair_sends_only_the_spoken_words_to_the_planner_lock()
    {
        var run = await DialoguePlan(null, 60);
        var state = SceneVideoLoop.State(run);
        state.Input = state.Input with { ClipSeconds = 10 };
        var workspace = await memory.CreateAsync("Commercial");
        var client = new TracedClientFactory(request =>
        {
            var payload = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement;
            var context = JsonDocument.Parse(payload.GetProperty("messages")[1].GetProperty("content").GetString()!).RootElement;
            Assert.Equal("Someone answered.", Assert.Single(context.GetProperty("lockedDialogue").EnumerateArray()).GetString());
            var clips = Enumerable.Range(1, 6).Select(i => $"Shot {i}." + (i == 6 ? " <d>[English] Someone answered.</d>" : ""));
            return new(System.Net.HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(
                new { message = new { content = JsonSerializer.Serialize(new { clips }) } }) };
        });
        var plan = await new OllamaSceneVideoPlanner(client).PlanAsync(workspace, state, [10, 10, 10, 10, 10, 10], default);
        Assert.Equal(6, plan.Clips.Count);
        Assert.Empty(renderer.Requests);
    }

    [Fact]
    public async Task Restores_single_tagged_slot_without_touching_visual_text_or_skipping_approval()
    {
        var run = await DialoguePlan("Sign says \"Hello\". Narrator: \"Someone called.\"", 15);
        Assert.Equal("review", run.Question!.Kind);
        Assert.Equal("Sign says \"Hello\". Narrator: <d>[English] Someone answered.</d>",
            Assert.Single(SceneVideoLoop.State(run).Clips).Prompt);
        Assert.Empty(renderer.Requests);
    }

    [Fact]
    public async Task Missing_speech_gets_one_persisted_retry_then_only_applicable_choices()
    {
        var run = await DialoguePlan(null);
        Assert.Null(run.Question);
        Assert.True(SceneVideoLoop.State(run).DialogueRepairAttempted);
        run = await Tick(run.Id);
        Assert.Equal("dialogue-review", run.Question!.Kind);
        Assert.Equal(new[] { "original", "edit", "silent" }, run.Question.Choices.Select(c => c.Id));
        var review = SceneVideoLoop.State(run).DialogueReview!;
        Assert.Equal("Someone answered.", Assert.Single(review.Requested));
        Assert.Empty(review.Proposed);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "original", null));
        await Tick(run.Id);
        planner.Spoken = "Narrator: \"Someone answered.\"";
        run = await Tick(run.Id);
        Assert.Equal("review", run.Question!.Kind);
        Assert.Null(SceneVideoLoop.State(run).DialogueReview);
        Assert.Empty(renderer.Requests);
    }

    [Theory]
    [InlineData("edit", "Hello.\nGoodbye.", "Narrator: \"Hello.\" Narrator: \"Goodbye.\"", "Hello. Goodbye.")]
    [InlineData("accept", null, "Narrator: \"Not approved.\"", "Someone called.")]
    [InlineData("silent", null, "The traveller smiles.", "")]
    public async Task Dialogue_choice_preserves_the_review_gate(string choice, string? edit, string next, string expected)
    {
        var run = await DialoguePlan("Narrator: \"Someone called.\"");
        run = await Tick(run.Id);
        Assert.Equal("dialogue-review", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == "accept");
        Assert.Equal("Someone called.", Assert.Single(SceneVideoLoop.State(run).DialogueReview!.Proposed));
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, choice, edit));
        await Tick(run.Id);
        planner.Spoken = next;
        run = await Tick(run.Id);
        Assert.Equal("review", run.Question!.Kind);
        var state = SceneVideoLoop.State(run);
        Assert.False(state.PlanReviewed);
        Assert.Equal(expected, SceneNativeSpeech.Expected(state.Clips[0]));
        Assert.Null(state.DialogueReview);
        Assert.Empty(renderer.Requests);
    }

    [Fact]
    public async Task Invalid_edits_and_unwanted_speech_cannot_bypass_review()
    {
        var run = await DialoguePlan("Narrator: <d>[French] Bonjour.</d>");
        run = await Tick(run.Id);
        Assert.DoesNotContain(run.Question!.Choices, c => c.Id == "accept");
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "edit", "  "));
        run = await Tick(run.Id);
        Assert.Equal("dialogue-review", run.Question!.Kind);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "silent", null));
        await Tick(run.Id);
        run = await Tick(run.Id);
        Assert.Equal("dialogue-review", run.Question!.Kind);
        Assert.DoesNotContain(run.Question.Choices, c => c.Id == "accept");
        Assert.Empty(renderer.Requests);
    }

    [Fact]
    public async Task Replacement_planner_compacts_memory_and_expands_only_on_context_overflow()
    {
        var now = DateTimeOffset.UtcNow;
        var workspace = new SceneWorkspace("ws", "Film", now, [new("maya", "Maya", "Character")],
            [new(1, "maya", "coat", "red", "", now),
             new(2, "maya", "coat", "blue", new string('X', 70000), now),
             new(3, "maya", "action", "steps forward", "private note", now, IsEvent: true, ParticipantIds: ["maya"])]);
        var state = new SceneVideoState
        {
            Input = new("r", "ws", "Bridge the doorway", 10, 10, ReplaceClipIndex: 2, KeepLaterClips: true),
            Model = "test-model",
            NextFilmAnchor = new(3, "third", "Maya turns left", 10, null, null)
        };
        var sizes = new List<int>();
        var contexts = new List<string>();
        var client = new TracedClientFactory(request =>
        {
            var payload = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement;
            sizes.Add(payload.GetProperty("options").GetProperty("num_ctx").GetInt32());
            contexts.Add(payload.GetProperty("messages")[1].GetProperty("content").GetString()!);
            Assert.Equal("test-model", payload.GetProperty("model").GetString());
            return sizes.Count == 1
                ? new(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"the prompt is longer than the context length currently available to the model"}""") }
                : new(System.Net.HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(new { message = new { content = JsonSerializer.Serialize(new { clips = new[] { "Maya walks." } }) } }) };
        });
        var plan = await new OllamaSceneVideoPlanner(client).PlanAsync(workspace, state, [10], default);
        Assert.Equal("Maya walks.", Assert.Single(plan.Clips));
        Assert.Equal(new[] { 16384, 32768 }, sizes);
        Assert.Equal(contexts[0], contexts[1]);
        var data = JsonDocument.Parse(contexts[0]).RootElement;
        Assert.Equal(2, data.GetProperty("replacingFilmSlot").GetInt32());
        Assert.Equal("Maya turns left", data.GetProperty("nextClipAnchor").GetProperty("prompt").GetString());
        Assert.Equal("blue", Assert.Single(data.GetProperty("facts").EnumerateArray()).GetProperty("Value").GetString());
        Assert.Equal("steps forward", data.GetProperty("recentEvents")[0].GetProperty("Value").GetString());
        Assert.DoesNotContain("Note", contexts[0]);
        Assert.Equal(70000, workspace.History[1].Note.Length);
    }

    [Theory]
    [InlineData(400, "prompt is longer than the context length", 2, "planner_context_limit")]
    [InlineData(400, "bad schema", 1, "planner_rejected")]
    [InlineData(404, "not found", 1, "planner_model_missing")]
    [InlineData(403, "denied", 1, "planner_access")]
    [InlineData(503, "busy", 1, null)]
    public async Task Replacement_planning_handles_rejections_before_any_render(int status, string error, int expectedCalls, string? code)
    {
        var run = await Create(seconds: 10);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.Input = state.Input with { StoryMode = "continue", ReplaceClipIndex = 2, KeepLaterClips = true };
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        lease.Run.Phase = "plan";
        var calls = 0;
        var client = new TracedClientFactory(_ =>
        {
            calls++;
            return new((System.Net.HttpStatusCode)status) { Content = System.Net.Http.Json.JsonContent.Create(new { error = error + " PRIVATE-DETAIL" }) };
        });
        var loop = new SceneVideoLoop(runs, memory, new OllamaSceneVideoPlanner(client), interpreter, renderer,
            options, NullLogger<SceneVideoLoop>.Instance);
        await loop.StepAsync(lease, default);
        run = (await runs.GetAsync(run.Id))!;
        Assert.Equal(expectedCalls, calls);
        Assert.Empty(renderer.Requests);
        Assert.Empty(SceneVideoLoop.State(run).Clips);
        Assert.Equal(state.WorkspaceRevision, ScenePromptReducer.Revision(await memory.GetAsync(run.WorkspaceId)));
        Assert.DoesNotContain(await runs.EventsAsync(run.Id), e => e.Message.Contains("PRIVATE-DETAIL"));
        if (code == null)
        {
            Assert.Null(run.Question);
            Assert.Equal("running", run.Status);
            Assert.Equal(1, run.Failures);
            return;
        }
        Assert.Equal("waiting", run.Status);
        Assert.Equal(code, run.Question!.Code);
        Assert.Contains("Clip 2", run.Question.Prompt);
        Assert.Contains("Ollama", run.Question.Prompt);
        Assert.Contains($"HTTP {status}", run.Question.Prompt);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "retry", null));
        await Tick(run.Id);
        run = await Tick(run.Id);
        Assert.Equal("prepare", run.Phase);
        Assert.Equal(2, SceneVideoLoop.FilmSlot(SceneVideoLoop.State(run)));
        Assert.True(SceneVideoLoop.State(run).Input.KeepLaterClips);
        Assert.Empty(renderer.Requests);
    }

    [Fact]
    public void Replacement_planning_starts_from_previous_shot_without_replaying_future_events()
    {
        var now = DateTimeOffset.UtcNow;
        var shots = new[] { "first", "old", "next" }.Select((id, i) =>
            new ScenePromptRecord(id, "Maya walks.", "clip", "test", i + 1, i + 1, now, DurationSeconds: 10)).ToArray();
        var workspace = new SceneWorkspace("ws", "Film", now, [new("maya", "Maya", "Character")],
            [new(1, "maya", "mood", "calm", "", now, PromptId: "first"),
             new(2, "maya", "mood", "worried", "", now, PromptId: "old"),
             new(3, "maya", "action", "runs away", "", now, PromptId: "next", IsEvent: true),
             new(4, "maya", "hair", "brown", "", now)], shots);
        var state = new SceneVideoState
        {
            Input = new("r", "ws", "Maya looks up.", 10, 10, StoryMode: "continue", ReplaceClipIndex: 2, KeepLaterClips: true),
            NextFilmAnchor = new(3, "next", "Maya runs away", 10, null, null)
        };
        var scoped = SceneVideoMemoryScope.ForPlanning(workspace, state);
        Assert.Equal(new[] { "calm", "brown" }, scoped.History.Select(f => f.Value));
        Assert.Equal(4, workspace.History.Count);
        var span = Stage3DVideoChoreographyCompiler.ReplacementWindow(state, workspace, 1)!;
        Assert.Equal(10, 30 * span.StartFraction, 6);
        Assert.Equal(20, 30 * span.EndFraction, 6);
    }

    [Fact]
    public void Clip_two_replacement_uses_original_time_span_for_3D_direction_and_foley()
    {
        var now = DateTimeOffset.UtcNow;
        var shots = new[] { 8, 12, 10 }.Select((seconds, i) =>
            new ScenePromptRecord($"shot{i}", "shot", "clip", "fake", i, i, now, DurationSeconds: seconds)).ToArray();
        var workspace = new SceneWorkspace("ws", "Film", now, [], [], shots);
        var state = new SceneVideoState
        {
            Input = new("r", "ws", "Bridge the doorway", 10, 10, ReplaceClipIndex: 2, KeepLaterClips: true),
            FilmClipCount = 3,
            Clips = [new() { ShotId = "new", DurationSeconds = 10 }],
            VerifiedShotStagings = [new("ws", "shot", "stage", 1, 30, 1, 95, [], [], null, "stage", now,
                ActionBeats: ["1s-3s: enters", "10s-12s: sits", "22s-24s: leaves"],
                SoundCues: ["1s-3s [foley]: door", "11s-12s [foley]: chair", "22s-24s [foley]: footsteps"])]
        };
        state.ReplacementStageWindow = Stage3DVideoChoreographyCompiler.ReplacementWindow(state, workspace, 1);
        state = JsonSerializer.Deserialize<SceneVideoState>(JsonSerializer.Serialize(state))!;
        var directive = Assert.Single(Stage3DVideoChoreographyCompiler.BuildPlannerDirectives(state, [10])!);
        Assert.Equal(8, directive.SourceStartSec);
        Assert.Equal(20, directive.SourceEndSec);
        Assert.Equal("1.67s-3.33s: sits", directive.SubjectBlockingDirective);
        var cue = Assert.Single(Stage3DVideoChoreographyCompiler.ExtractGrounded3DFoleyCues(state, 0, 10));
        Assert.Equal("chair", cue.Description);
        Assert.Equal(2.5, cue.StartSeconds);
    }

    [Fact]
    public async Task Three_clips_preserve_order_durations_memory_and_continuation_frames()
    {
        var run = await Create();
        for (var step = 0; step < 20 && !run.IsTerminal; step++) run = await Tick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Equal(new[] { 15, 15, 1 }, renderer.Requests.Select(r => r.DurationSeconds));
        Assert.Null(renderer.Requests[0].FirstFrameUrl);
        Assert.Equal("https://cynelo.test/frame/1.jpg", renderer.Requests[1].FirstFrameUrl);
        Assert.Equal("https://cynelo.test/frame/2.jpg", renderer.Requests[2].FirstFrameUrl);
        Assert.Equal(new[] { 0, 1, 2 }, interpreter.HistorySizes);
        Assert.Equal(3, (await memory.GetAsync(run.WorkspaceId)).Prompts!.Count);
        Assert.Contains(await runs.EventsAsync(run.Id), e => e.Agent == "Director" && e.Message.Contains("Routing"));
        var reopened = new SqliteAgentRunStore(Path.Combine(dir, "runs.db"));
        Assert.Equal("completed", (await reopened.GetAsync(run.Id))!.Status);
    }
    [Fact]
    public async Task Sequence_only_sends_designs_for_actual_participants_to_renderer()
    {
        var workspace = await memory.ConnectAsync("Story with available designs", new("cynelo", "test", "story"));
        workspace = await memory.SyncStudioAsync(workspace.Id, "traveller", new("traveller", 1, "Traveller", "Character",
            new Dictionary<string, string> { ["appearance"] = "Red coat" }));
        foreach (var name in new[] { "Ryan", "Raha", "Sword", "Magical Dragon" })
            workspace = await memory.SyncStudioAsync(workspace.Id, name, new(name, 1, name,
                name is "Ryan" or "Raha" ? "Character" : "Object", new Dictionary<string, string> { ["appearance"] = "Unrelated " + name }));
        var run = await runs.CreateAsync(new() { RequestId = Guid.NewGuid().ToString(), RequestHash = "scope", WorkspaceId = workspace.Id,
            Workflow = "scene-video", ScenarioId = "scene-video-chain", State = JsonSerializer.SerializeToElement(new SceneVideoState {
                Input = new("test", workspace.Id, "The traveller walks through a forest toward a bridge.", 30, 15),
                WorkspaceRevision = ScenePromptReducer.Revision(workspace), Model = "fake" }) });
        for (var step = 0; step < 16 && !run.IsTerminal; step++) run = await Tick(run.Id);
        Assert.Equal("completed", run.Status); Assert.Equal(2, renderer.Requests.Count);
        Assert.All(renderer.Requests, request => {
            Assert.Contains("Red coat", request.Prompt);
            foreach (var unrelated in new[] { "Ryan", "Raha", "Sword", "Magical Dragon" }) Assert.DoesNotContain(unrelated, request.Prompt);
        });
        Assert.All(interpreter.ContextNames, names => Assert.Equal(new[] { "Traveller" }, names));
        Assert.Equal(new[] { "Traveller" }, planner.ContextNames);
        Assert.Equal(5, (await memory.GetAsync(workspace.Id)).Entities.Count); // Availability was not deleted to achieve isolation.
    }
    [Fact]
    public async Task Reference_selection_is_reported_and_survives_restart()
    {
        renderer.ReportQueued = true;
        var run = await Create(seconds: 15);
        for (var i = 0; i < 4; i++) run = await Tick(run.Id);
        Assert.Equal("poll", run.Phase);
        Assert.Contains("8 of 10 reference images across 5 designs", run.Summary);
        var reopened = new SqliteAgentRunStore(Path.Combine(dir, "runs.db"));
        var clip = Assert.Single(SceneVideoLoop.State((await reopened.GetAsync(run.Id))!).Clips);
        Assert.Equal(new SceneRenderReferences(8, 10, 5), clip.References);
    }
    [Fact]
    public async Task Human_review_accepts_free_text_replans_and_requires_explicit_approval()
    {
        var run = await Tick((await Create(review: true)).Id);
        Assert.Equal("waiting", run.Status); Assert.Equal("review", run.Question!.Kind);
        var oldRevision = run.Revision; var oldQuestion = run.Question.Id;
        run = await runs.ReplyAsync(run.Id, run.Revision, new(oldQuestion, null, "Make the ending joyful"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runs.ReplyAsync(run.Id, oldRevision, new(oldQuestion, "approve", null)));
        run = await Tick(run.Id); Assert.Equal("plan", run.Phase);
        run = await Tick(run.Id); Assert.Equal("waiting", run.Status);
        Assert.Contains("joyful", planner.Clarifications!);
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "approve", null));
        run = await Tick(run.Id); Assert.Equal("prepare", run.Phase); Assert.Null(run.Question);
        Assert.True(SceneVideoLoop.State(run).PlanReviewed); Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task Crash_after_scene_commit_replays_without_duplicate_shot()
    {
        var run = await Tick((await Create(seconds: 15)).Id); run = await Tick(run.Id);
        Assert.Equal("commit", run.Phase);
        await memory.ApplyPromptAsync(run.WorkspaceId, SceneVideoLoop.State(run).Clips[0].Preview!);
        run = await Tick(run.Id);
        Assert.Equal("submit", run.Phase); Assert.Single((await memory.GetAsync(run.WorkspaceId)).Prompts!);
        run = await Tick(run.Id); Assert.Equal("completed", run.Status);
    }
    [Fact]
    public async Task Lost_render_response_reuses_the_same_key_after_human_retry()
    {
        var run = await Create(seconds: 15);
        var state = SceneVideoLoop.State(run); state.MaxAttempts = 1;
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        lease.Run.State = JsonSerializer.SerializeToElement(state); await runs.SaveAsync(lease, "test", "setup", "Ready");
        run = await Tick(run.Id); run = await Tick(run.Id); run = await Tick(run.Id);
        renderer.LoseResponse = true; run = await Tick(run.Id);
        Assert.Equal("waiting", run.Status); Assert.Single(renderer.Keys);
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "retry", "Connection restored"));
        await Tick(run.Id); renderer.LoseResponse = false; run = await Tick(run.Id);
        Assert.Equal("completed", run.Status); Assert.Equal(2, renderer.Keys.Count);
        Assert.Equal(renderer.Keys[0], renderer.Keys[1]);
    }
    [Fact]
    public async Task Cancel_invalidates_worker_lease_and_releases_workspace()
    {
        var run = await Create(); var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        Assert.Null(await runs.ClaimAsync(TimeSpan.FromMinutes(1)));
        await runs.CancelAsync(run.Id);
        Assert.False(await runs.RenewAsync(lease, TimeSpan.FromMinutes(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => runs.SaveAsync(lease, "worker", "done", "Stale write"));
        Assert.Equal("cancelled", (await runs.GetAsync(run.Id))!.Status);
    }
    [Fact]
    public async Task Admission_is_idempotent_and_blocks_concurrent_scene_writers()
    {
        var run = await Create();
        Assert.Equal(run.Id, (await runs.CreateAsync(run)).Id);
        run.RequestHash = "different";
        await Assert.ThrowsAsync<InvalidOperationException>(() => runs.CreateAsync(run));
        run.RequestId = "other"; run.Id = Guid.NewGuid().ToString("N");
        await Assert.ThrowsAsync<InvalidOperationException>(() => runs.CreateAsync(run));
    }
    [Fact]
    public async Task Missing_renderer_pauses_without_claiming_completion()
    {
        renderer.IsConfigured = false;
        var run = await Create(seconds: 15);
        for (var i = 0; i < 4; i++) run = await Tick(run.Id);
        Assert.Equal("waiting", run.Status); Assert.Empty(renderer.Requests); Assert.Contains("not connected", run.Question!.Prompt);
    }
    [Fact]
    public async Task External_memory_change_stops_rendering()
    {
        var run = await Create(seconds: 15);
        for (var i = 0; i < 3; i++) run = await Tick(run.Id);
        await memory.UpdatePromptMetadataAsync(run.WorkspaceId, SceneVideoLoop.State(run).Clips[0].ShotId, "Changed", null, null);
        run = await Tick(run.Id);
        Assert.Equal("conflict", run.Question!.Kind); Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task Expired_lease_can_be_reclaimed_but_old_worker_cannot_save()
    {
        var run = await Create(); var stale = (await runs.ClaimAsync(TimeSpan.FromMilliseconds(-1)))!;
        var replacement = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        Assert.Equal(run.Id, replacement.Run.Id); Assert.NotEqual(stale.Token, replacement.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runs.SaveAsync(stale, "old", "done", "Stale worker"));
        await runs.SaveAsync(replacement, "new", "resumed", "Recovered");
        Assert.Equal("Recovered", (await runs.GetAsync(run.Id))!.Summary);
    }
    [Fact]
    public async Task External_edit_after_interrupted_commit_is_not_absorbed_into_the_render()
    {
        var run = await Tick((await Create(seconds: 15)).Id); run = await Tick(run.Id);
        var clip = SceneVideoLoop.State(run).Clips[0];
        await memory.ApplyPromptAsync(run.WorkspaceId, clip.Preview!);
        await memory.UpdatePromptMetadataAsync(run.WorkspaceId, clip.ShotId, "Different scene", null, null);
        run = await Tick(run.Id);
        Assert.Equal("waiting", run.Status); Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task Director_and_specialist_execute_through_actor_mailboxes()
    {
        var run = await Create(review: true);
        using var runtime = new InMemoryActorRuntime(); await runtime.InitializeAsync(new Dictionary<string, object>());
        var worker = new SceneVideoWorker(runs, Loop(), runtime, options, NullLogger<SceneVideoWorker>.Instance);
        await worker.ExecuteLeaseAsync((await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!, default);
        var saved = (await runs.GetAsync(run.Id))!;
        Assert.Equal("waiting", saved.Status);
        // Phase C: full run-scoped roster stays registered while the run is not terminal.
        var active = (await runtime.GetActiveActorIdsAsync()).ToList();
        foreach (var role in SceneVideoRoles.Agents)
            Assert.Contains(SceneVideoWorker.ActorId(run.Id, role), active);
        Assert.DoesNotContain(active, id => id.Contains("scene-specialist-", StringComparison.Ordinal));
        await runtime.ShutdownAsync();
    }

    [Fact]
    public async Task Run_scoped_specialists_survive_across_ticks()
    {
        var run = await Create(review: true);
        using var runtime = new InMemoryActorRuntime(); await runtime.InitializeAsync(new Dictionary<string, object>());
        var worker = new SceneVideoWorker(runs, Loop(), runtime, options, NullLogger<SceneVideoWorker>.Instance);
        await worker.ExecuteLeaseAsync((await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!, default);
        Assert.NotNull(await runtime.GetActorAsync<SceneVideoDirectorActor>(SceneVideoWorker.DirectorId(run.Id)));
        Assert.NotNull(await runtime.GetActorAsync<SceneVideoRoleActor>(SceneVideoWorker.AudioId(run.Id)));
        Assert.NotNull(await runtime.GetActorAsync<SceneVideoRoleActor>(SceneVideoWorker.ActorId(run.Id, SceneVideoRoles.Planner)));
        // Same runtime, second claim: Ensure must reuse the run-scoped mailboxes.
        run = (await runs.GetAsync(run.Id))!;
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "approve", null));
        await worker.ExecuteLeaseAsync((await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!, default);
        Assert.NotNull(await runtime.GetActorAsync<SceneVideoDirectorActor>(SceneVideoWorker.DirectorId(run.Id)));
        Assert.NotNull(await runtime.GetActorAsync<SceneVideoRoleActor>(SceneVideoWorker.ActorId(run.Id, SceneVideoRoles.VisualCritic)));
        await runtime.ShutdownAsync();
    }
    private async Task<AgentRun> WaitingRun(int clips = 2, string kind = "timeout", bool waiting = true)
    {
        var workspace = await memory.CreateAsync("Waiting render");
        return await runs.CreateAsync(new() { RequestId = Guid.NewGuid().ToString(), RequestHash = "waiting", WorkspaceId = workspace.Id,
            Workflow = "scene-video", ScenarioId = "scene-video-chain", Phase = "poll", Status = waiting ? "waiting" : "running",
            Question = waiting ? new("original-question", kind, "Keep waiting?", [new("wait", "Keep waiting")]) : null,
            State = JsonSerializer.SerializeToElement(new SceneVideoState {
                Input = new("waiting", workspace.Id, "A traveller arrives home.", clips * 15, 15),
                WorkspaceRevision = ScenePromptReducer.Revision(workspace), Model = "fake",
                Clips = Enumerable.Range(0, clips).Select(i => new SceneVideoClip { ShotId = "shot-" + i,
                    DurationSeconds = 15, Status = i == 0 ? "rendering" : "planned",
                    ProviderJobId = i == 0 ? "existing-job" : null,
                    SubmittedAt = i == 0 ? DateTimeOffset.UtcNow.AddHours(-1) : null }).ToList()
            }) });
    }
    private void MakeDue(string id)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(dir, "runs.db")); db.Open();
        using var cmd = db.CreateCommand(); cmd.CommandText = "UPDATE agent_runs SET due=0 WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id); cmd.ExecuteNonQuery();
    }
    [Fact]
    public async Task Waiting_checks_record_each_message_without_duplicate_submissions()
    {
        var run = await WaitingRun();
        Assert.Null(await runs.ClaimAsync(TimeSpan.FromMinutes(1))); // Explicit opt-in is required.
        run = await Tick(run.Id);
        Assert.Equal("waiting", run.Status); Assert.Equal("original-question", run.Question!.Id);
        var clip = SceneVideoLoop.State(run).Clips[0];
        Assert.True(clip.LastCheckSucceeded); Assert.NotNull(clip.LastCheckedAt);
        Assert.Equal("running", clip.RendererStatus); Assert.Empty(renderer.Requests);
        var count = (await runs.EventsAsync(run.Id)).Count;
        Assert.Null(await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors));
        MakeDue(run.Id); run = await Tick(run.Id);
        var nextEvents = await runs.EventsAsync(run.Id);
        Assert.Equal(count + 2, nextEvents.Count); // Each real poll has one request and one reply.
        Assert.Equal(nextEvents[^2].Route!.ExchangeId, nextEvents[^1].Route!.ExchangeId);
        Assert.Equal("Director", nextEvents[^2].Route!.From);
        Assert.Equal("Director", nextEvents[^1].Route!.To);
        Assert.Equal(2, renderer.CheckCount); Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task Verified_running_job_clears_obsolete_retry_question_without_resubmitting()
    {
        var run = await WaitingRun(kind: "retry");
        var key = SceneVideoLoop.RenderKey(run, SceneVideoLoop.State(run));
        run = await Tick(run.Id);
        Assert.Equal("running", run.Status); Assert.Null(run.Question); Assert.Equal(0, run.Failures);
        Assert.Equal(key, SceneVideoLoop.RenderKey(run, SceneVideoLoop.State(run)));
        Assert.NotNull(SceneVideoLoop.State(run).Clips[0].WaitExtendedAt);
        Assert.Contains("Tracking recovered", run.Summary); Assert.Empty(renderer.Requests);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runs.ReplyAsync(run.Id, run.Revision,
            new("original-question", "retry", null)));
    }
    [Fact]
    public async Task Waiting_completion_survives_restart_and_requires_decision_before_next_clip()
    {
        var run = await WaitingRun(); renderer.PollStatus = "completed";
        var reopened = new SqliteAgentRunStore(Path.Combine(dir, "runs.db"));
        var lease = await reopened.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors);
        Assert.NotNull(lease); Assert.True(await reopened.RenewAsync(lease, TimeSpan.FromMinutes(1)));
        await Loop().StepAsync(lease, default); run = (await reopened.GetAsync(run.Id))!;
        Assert.Equal("waiting", run.Status); Assert.Equal("continue", run.Question!.Kind);
        Assert.Equal("completed", SceneVideoLoop.State(run).Clips[0].Status);
        Assert.NotNull(SceneVideoLoop.State(run).Clips[0].VideoUrl); Assert.Equal(1, SceneVideoLoop.State(run).Current);
        Assert.Empty(renderer.Requests); MakeDue(run.Id);
        Assert.Null(await reopened.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.ReplyAsync(run.Id, 0, new("original-question", "wait", null)));
        run = await reopened.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "continue", null));
        run = await Tick(run.Id); Assert.Equal("running", run.Status); Assert.Equal("prepare", run.Phase);
        Assert.Null(run.Question); Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task Waiting_final_clip_completion_finishes_run_without_an_obsolete_question()
    {
        var run = await WaitingRun(clips: 1); renderer.PollStatus = "completed";
        run = await Tick(run.Id); Assert.Equal("completed", run.Status); Assert.Null(run.Question);
        Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task Waiting_failure_requires_explicit_retry_and_network_failure_keeps_monitoring()
    {
        var run = await WaitingRun(); renderer.PollFailure = true;
        run = await Tick(run.Id); Assert.Equal("timeout", run.Question!.Kind);
        Assert.False(SceneVideoLoop.State(run).Clips[0].LastCheckSucceeded);
        Assert.Contains("retry automatically", run.Summary);
        renderer.PollFailure = false; renderer.PollStatus = "failed"; MakeDue(run.Id);
        run = await Tick(run.Id); Assert.Equal("render-failed", run.Question!.Kind);
        Assert.Equal(1, SceneVideoLoop.State(run).Clips[0].RenderAttempt); Assert.Empty(renderer.Requests);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Human_reply_or_cancel_invalidates_in_flight_observation(bool cancel)
    {
        var run = await WaitingRun();
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors))!;
        if (cancel) await runs.CancelAsync(run.Id);
        else await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "wait", null));
        Assert.False(await runs.RenewAsync(lease, TimeSpan.FromMinutes(1)));
        await Assert.ThrowsAsync<OperationCanceledException>(() => Loop().StepAsync(lease, default));
        run = (await runs.GetAsync(run.Id))!; Assert.Equal(cancel ? "cancelled" : "queued", run.Status);
    }
    [Fact]
    public async Task Deadline_checks_completed_job_before_asking_to_wait_and_preserves_submission_time()
    {
        var run = await WaitingRun(waiting: false); renderer.PollStatus = "completed";
        run = await Tick(run.Id); Assert.Null(run.Question); Assert.Equal("prepare", run.Phase);
        Assert.Equal("completed", SceneVideoLoop.State(run).Clips[0].Status);
    }
    [Fact]
    public async Task A_long_queue_wait_does_not_use_up_the_active_render_deadline()
    {
        var run = await WaitingRun(waiting: false);
        var submitted = SceneVideoLoop.State(run).Clips[0].SubmittedAt;
        options.CurrentValue.RenderTimeoutMinutes = 120;
        renderer.PollStatus = "queued";
        renderer.PollProgress = new(null, "Queued", "Next in line", DateTimeOffset.UtcNow);
        run = await Tick(run.Id);
        var queued = SceneVideoLoop.State(run).Clips[0].LastQueuedAt;
        Assert.NotNull(queued);
        options.CurrentValue.RenderTimeoutMinutes = 45;
        renderer.PollStatus = "running";
        renderer.PollProgress = new(10, "Generating video", "Sampling", DateTimeOffset.UtcNow);
        MakeDue(run.Id); run = await Tick(run.Id);
        MakeDue(run.Id); run = await Tick(run.Id);
        var clip = SceneVideoLoop.State(run).Clips[0];
        Assert.Null(run.Question); Assert.Equal("running", run.Status);
        Assert.Equal(submitted, clip.SubmittedAt); Assert.Equal(queued, clip.LastQueuedAt);
        Assert.Null(clip.WaitExtendedAt); Assert.Empty(renderer.Requests);
    }

    [Fact]
    public async Task A_queue_timeout_resumes_only_on_confirmation_that_this_job_started()
    {
        var run = await WaitingRun(waiting: false);
        renderer.PollStatus = "queued";
        renderer.PollProgress = new(null, "Queued", "Next in line", DateTimeOffset.UtcNow);
        run = await Tick(run.Id);
        Assert.Equal("renderer_queued", run.Question?.Code);
        Assert.Equal("wait", Assert.Single(run.Question!.Choices).Id);
        renderer.PollStatus = "running";
        renderer.PollProgress = new(null, "Status unavailable", null, DateTimeOffset.UtcNow);
        MakeDue(run.Id); run = await Tick(run.Id);
        Assert.Equal("waiting", run.Status);
        renderer.PollProgress = new(12, "Generating video", "Sampling", DateTimeOffset.UtcNow);
        MakeDue(run.Id); run = await Tick(run.Id);
        Assert.Null(run.Question); Assert.Equal("running", run.Status);
        Assert.Equal("existing-job", SceneVideoLoop.State(run).Clips[0].ProviderJobId);
        Assert.Empty(renderer.Requests);
    }

    [Fact]
    public async Task Extending_wait_does_not_change_original_submission_time()
    {
        var run = await WaitingRun(); var submitted = SceneVideoLoop.State(run).Clips[0].SubmittedAt;
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "wait", null));
        run = await Tick(run.Id);
        Assert.Equal(submitted, SceneVideoLoop.State(run).Clips[0].SubmittedAt);
        Assert.NotNull(SceneVideoLoop.State(run).Clips[0].WaitExtendedAt);
    }
    [Fact]
    public async Task Progress_flows_through_polls_with_paired_message_routes()
    {
        options.CurrentValue.RenderTimeoutMinutes = 240;
        renderer.PollProgress = new(63, "Generating video", "Sampling frames", DateTimeOffset.UtcNow);
        var run = await WaitingRun(waiting: false);
        run = await Tick(run.Id);
        Assert.Contains("63%", run.Summary);
        Assert.Equal(63, SceneVideoLoop.State(run).Clips[0].Progress!.Percent);
        var count = (await runs.EventsAsync(run.Id)).Count;
        MakeDue(run.Id); run = await Tick(run.Id);
        var nextEvents = await runs.EventsAsync(run.Id);
        Assert.Equal(count + 2, nextEvents.Count); // Each real poll has one request and one reply.
        Assert.Equal(nextEvents[^2].Route!.ExchangeId, nextEvents[^1].Route!.ExchangeId);
        Assert.Equal("Director", nextEvents[^2].Route!.From);
        Assert.Equal("Director", nextEvents[^1].Route!.To);
        options.CurrentValue.RenderTimeoutMinutes = 1;
        MakeDue(run.Id); run = await Tick(run.Id); Assert.Equal("waiting", run.Status);
        renderer.PollProgress = new(100, "Processing video", "Encoding", DateTimeOffset.UtcNow);
        MakeDue(run.Id); run = await Tick(run.Id);
        Assert.Equal(99, SceneVideoLoop.State(run).Clips[0].Progress!.Percent);
        Assert.Contains("99%", run.Summary);
        renderer.PollFailure = true; MakeDue(run.Id); run = await Tick(run.Id);
        Assert.False(SceneVideoLoop.State(run).Clips[0].LastCheckSucceeded);
        Assert.Equal(99, SceneVideoLoop.State(run).Clips[0].Progress!.Percent);
        renderer.PollFailure = false; renderer.PollStatus = "completed";
        MakeDue(run.Id); run = await Tick(run.Id);
        Assert.Equal(100, SceneVideoLoop.State(run).Clips[0].Progress!.Percent);
        Assert.False(SceneVideoLoop.State(run).Clips[0].Progress!.Estimated);
        Assert.Equal("continue", run.Question!.Kind); Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task Planning_questions_are_never_claimed_for_render_monitoring()
    {
        var run = await Tick((await Create(review: true)).Id);
        Assert.Equal("review", run.Question!.Kind);
        Assert.Null(await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors));
        Assert.Equal(0, renderer.CheckCount);
    }
    public void Dispose() { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch (IOException) { } }
    private readonly Production production = new();
    private readonly Critic critic = new();
    private readonly Audio audio = new();
    [Fact]
    public async Task Director_works_on_an_independent_story_while_a_specialist_is_blocked()
    {
        var blocked = await DirectorRun();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SceneVideoProject>(TaskCreationOptions.RunContinuationsAsynchronously);
        production.ProjectGate = ct => { entered.TrySetResult(); return release.Task.WaitAsync(ct); };
        using var runtime = new InMemoryActorRuntime();
        await runtime.InitializeAsync(new Dictionary<string, object>());
        using var worker = new SceneVideoWorker(runs, Loop(), runtime, options, NullLogger<SceneVideoWorker>.Instance);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await worker.StartAsync(limit.Token);
        try
        {
            await entered.Task.WaitAsync(limit.Token);
            var other = await Create(review: true);
            while ((await runs.GetAsync(other.Id))!.Status != "waiting") await Task.Delay(50, limit.Token);
            Assert.Equal("project", (await runs.GetAsync(blocked.Id))!.Phase);
            Assert.Empty(renderer.Requests);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            release.TrySetResult(new SceneVideoProject("project"));
            await runtime.ShutdownAsync();
        }
    }

    private async Task<AgentRun> DirectorRun(int deferrals = 0)
    {
        var run = await ProductionRun(false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.Input = state.Input with { DirectorMode = true, SpeechLanguage = "none" };
        state.ServiceDeferrals = deferrals;
        state.AudioEnabled = state.SpeechReviewEnabled = true;
        state.ExpectedSpeechLanguage = "none";
        production.Speech = new("no-speech", null, 0, "", "No speech");
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Ready");
        return (await runs.GetAsync(run.Id))!;
    }

    [Theory]
    [InlineData("clean")]
    [InlineData("clipped")]
    [InlineData("changed during export")]
    [InlineData("memory changed")]
    [InlineData("missing")]
    [InlineData("unwanted speech")]
    [InlineData("concerns")]
    public async Task Director_uses_one_verified_mix_and_hands_back_only_unresolved_decisions(string condition)
    {
        var run = await DirectorRun();
        audio.ReviewStatus = condition == "concerns" ? "concerns" : "passed";
        production.RejectDelivery = condition == "changed during export";
        var report = new { clipping = condition == "clipped", clippedSamples = 0, sampleRate = 48000, peakDb = -3, loudnessDb = -17 };
        var clip = new { seconds = 15, prepared = report };
        if (condition != "missing") production.MixEvidence = JsonSerializer.SerializeToElement(new {
            available = true, silenceAll = false, master = report, continuousMusic = true,
            transcript = condition == "unwanted speech" ? "Unexpected" : "",
            clips = new[] { clip, clip }, boundaries = new[] { new { improvedLevelJumpDb = 3 } }
        });
        for (int i = 0; i < 55 && !run.IsTerminal && run.Status != "waiting"; i++)
        {
            if (run.Phase == "finish" && condition == "memory changed")
                await memory.UpdatePromptMetadataAsync(run.WorkspaceId, SceneVideoLoop.State(run).Clips[0].ShotId,
                    "Changed while mixing", null, null);
            run = await ActorTick(run.Id);
        }
        Assert.True(production.AudioCalls == 1, $"Stopped at {run.Phase}, {run.Question?.Kind}, {run.Status}");
        Assert.Equal(2, renderer.Requests.Count);
        Assert.Equal(0, production.PreviewCalls);
        Assert.Equal(2, JsonDocument.Parse(audio.LastReviewPrompt!).RootElement.GetProperty("shots").GetArrayLength());
        if (condition == "memory changed")
        {
            Assert.Equal("conflict", run.Question!.Kind);
            Assert.Null(SceneVideoLoop.State(run).VerifiedMixHash);
            Assert.Empty(production.Deliveries);
        }
        else if (condition == "clean")
        {
            Assert.Equal("completed", run.Status);
            Assert.Single(production.Deliveries);
            Assert.Equal(new string('a', 64), production.ReviewedHash);
        }
        else
        {
            Assert.Equal("audio-review", run.Question!.Kind);
            Assert.NotNull(SceneVideoLoop.State(run).DeliveryCheck);
            Assert.Null(SceneVideoLoop.State(run).VerifiedMixHash);
            Assert.Empty(production.Deliveries);
            if (production.RejectDelivery)
            {
                Assert.DoesNotContain(run.Question.Choices, c => c.Id == "improved");
                await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "original", null));
                run = await ActorTick(run.Id);
                run = await ActorTick(run.Id);
                Assert.Equal("completed", run.Status);
                Assert.Equal("original", production.AudioChoice);
                Assert.Equal(2, renderer.Requests.Count);
            }
        }
    }

    [Theory]
    [InlineData("renderer_busy", 0, true)]
    [InlineData("recovery_pending", 6, true)]
    [InlineData("renderer_busy", 8, false)]
    [InlineData("film_changed", 0, false)]
    public async Task Director_defers_only_transient_failures_within_budget(string code, int count, bool deferred)
    {
        var run = await DirectorRun(count);
        production.ProjectError = new SceneRenderInterventionException("Studio unavailable", code);
        run = await ActorTick(run.Id);
        if (deferred)
        {
            Assert.Null(run.Question);
            Assert.Equal("project", run.Phase);
            Assert.Equal(count + 1, SceneVideoLoop.State(run).ServiceDeferrals);
            Assert.True(run.DueAt > DateTimeOffset.UtcNow);
            Assert.Null(await runs.ClaimAsync(TimeSpan.FromMinutes(1)));
        }
        else Assert.Equal("retry", run.Question!.Kind);
        Assert.Empty(renderer.Requests);
    }

    [Fact]
    public async Task FilmQuality_reopens_a_saved_take_after_restart_without_submitting_and_uses_fresh_retry_keys()
    {
        var run = await ProductionRun(review:false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.Input = state.Input with { FilmQuality = true };
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "setup", "Ready");
        async Task Review(string? choice = null)
        {
            if (choice != null) await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, choice, null));
            for (int i = 0; i < 30; i++) {
                run = await ActorTick(run.Id);
                if (run.Status == "waiting" || run.IsTerminal) break;
            }
            Assert.Equal("continuity",run.Question?.Kind);
        }
        critic.Status = "concerns";
        await Review();
        Assert.Equal(5, SceneVideoLoop.State(run).Clips[0].CrewBrief.Count);
        Assert.Single(renderer.Requests);
        await Review("regenerate");
        Assert.Equal(2, SceneVideoLoop.State(run).Clips[0].Takes.Count);
        await Review("use-take-1");
        Assert.Equal(1, SceneVideoLoop.State(run).Clips[0].RenderAttempt);
        Assert.Equal(2, renderer.Requests.Count);
        await Review("regenerate");
        Assert.Equal(3, SceneVideoLoop.State(run).Clips[0].RenderAttempt);
        Assert.Equal(3, renderer.Requests.Count);
    }

    private async Task<AgentRun> ProductionRun(bool review = true)
    {
        var run = await Create(review, seconds: 30);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run); state.ProductionEnabled = true;
        state.StoryId = "story"; state.StoryName = "Traveller"; state.Input = state.Input with { StoryMode = "continue" };
        lease.Run.Phase = "project"; lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Ready"); return (await runs.GetAsync(run.Id))!;
    }
    private async Task<AgentRun> ActorTick(string id, bool delaySavedReply = false,
        IScenePromptInterpreter? sceneInterpreter = null, TimeProvider? clock = null, ISceneDirectorAdvisor? advisor = null)
    {
        using var runtime = new InMemoryActorRuntime(); await runtime.InitializeAsync(new Dictionary<string, object>());
        // Reopen the durable store each step to exercise restart boundaries.
        IAgentRunStore reopened = new SqliteAgentRunStore(Path.Combine(dir, "runs.db"));
        if (delaySavedReply) {
            var proxy = System.Reflection.DispatchProxy.Create<IAgentRunStore, DelayedSaveStore>();
            ((DelayedSaveStore)(object)proxy).Inner = reopened;
            reopened = proxy;
        }
        var loop = new SceneVideoLoop(reopened, memory, planner, sceneInterpreter ?? interpreter, renderer, options,
            NullLogger<SceneVideoLoop>.Instance, production: production, critic: critic, audio: audio, directorAdvisor: advisor)
            { PlanClock = clock ?? TimeProvider.System };
        var worker = new SceneVideoWorker(reopened, loop, runtime, options, NullLogger<SceneVideoWorker>.Instance);
        var lease = await reopened.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors);
        Assert.NotNull(lease);
        await worker.ExecuteLeaseAsync(lease, default);
        var saved = (await reopened.GetAsync(id))!;
        var active = (await runtime.GetActiveActorIdsAsync()).ToList();
        if (saved.IsTerminal)
            Assert.Empty(active);
        else
            foreach (var role in SceneVideoRoles.Agents)
                Assert.Contains(SceneVideoWorker.ActorId(id, role), active);
        await runtime.ShutdownAsync();
        return saved;
    }
    [Fact]
    public async Task Saved_checkpoint_does_not_cancel_its_pending_actor_reply()
    {
        var run = await Create(review: true);
        var saved = await ActorTick(run.Id, delaySavedReply: true);
        Assert.Equal("waiting", saved.Status);
        Assert.Equal("review", saved.Question!.Kind);
        Assert.True(saved.Revision > run.Revision);
    }
    public class DelayedSaveStore : System.Reflection.DispatchProxy
    {
        public IAgentRunStore Inner = null!;
        private readonly TaskCompletionSource renewed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            var result = method!.Invoke(Inner, args);
            if (method.Name == nameof(IAgentRunStore.RenewAsync)) renewed.TrySetResult();
            if (method.Name == nameof(IAgentRunStore.SaveAsync)) return DelayReply((Task)result!, (CancellationToken)args![4]!);
            return result;
        }
        private async Task DelayReply(Task save, CancellationToken ct)
        {
            await save;
            await renewed.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
        }
    }
    [Fact]
    public async Task Production_actors_dry_run_plan_preserve_identity_and_deliver_only_after_review()
    {
        var run = await ProductionRun();
        for (var i = 0; i < 10 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("review", run.Question!.Kind); Assert.Empty(renderer.Requests);
        Assert.Empty((await memory.GetAsync(run.WorkspaceId)).Prompts ?? []);
        Assert.All(SceneVideoLoop.State(run).Clips, c => Assert.Contains(c.PlanDetails!.Participants, e => e.Name == "Traveller"));
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
        for (var i = 0; i < 20 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Equal("https://cynelo.test/finished.mp4", SceneVideoLoop.State(run).FinalVideoUrl);
        Assert.All(renderer.Requests, r => Assert.Equal("project", r.ProjectId));
        Assert.Single((await memory.GetAsync(run.WorkspaceId)).Entities);
        Assert.Equal(2, critic.Calls); Assert.Single(production.Deliveries);
        Assert.Equal(new[] { $"{run.Id}-1-1", $"{run.Id}-2-1" }, production.Deliveries[0]);
        var events = await runs.EventsAsync(run.Id);
        Assert.Contains(events, e => e.Agent == "Project agent");
        Assert.Contains(events, e => e.Agent == "Planner");
        Assert.Contains(events, e => e.Agent == "Scene Memory agent");
        Assert.Contains(events, e => e.Agent == "Render agent");
        Assert.Contains(events, e => e.Agent == "Visual critic");
        Assert.Contains(events, e => e.Agent == "Editor agent" && e.Kind == "completed");
        // No Director/Audio Engineer hat-switching onto other role labels as the executing agent for their phases.
        Assert.DoesNotContain(events, e => e.Agent == "Director" && e.Route is { From: "Director", To: "Video rendering" or "Film assembly" or "Project storage" });
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Planned_relationship_values_rebase_after_first_clip_and_saved_retry(bool savedRetry)
    {
        interpreter.RelationshipInValue = true;
        var run = await ProductionRun(false);
        for (var i = 0; i < 20 && !(run.Phase == "prepare" && SceneVideoLoop.State(run).Current == 1); i++)
            run = await ActorTick(run.Id);
        Assert.Equal("prepare", run.Phase);
        var state = SceneVideoLoop.State(run);
        Assert.Equal(1, state.Current);
        var plannedId = state.PlannedEntities.Single(e => e.Name == "Traveller").Id;
        var actualId = (await memory.GetAsync(run.WorkspaceId)).Entities.Single().Id;
        Assert.NotEqual(plannedId, actualId);
        var completedClip = JsonSerializer.Serialize(state.Clips[0]);
        var originalPreview = state.Clips[1].Preview!;
        Assert.Equal(plannedId, originalPreview.Extraction.Changes.Single(c => c.Property == "held_by").Value);
        if (savedRetry)
        {
            var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
            lease.Run.Status = "waiting"; lease.Run.Failures = 3;
            lease.Run.Question = new("saved-question", "retry", "Retry this step", [new("retry", "Retry this step")]);
            await runs.SaveAsync(lease, "test", "waiting", "Saved failed preparation");
            run = (await runs.GetAsync(run.Id))!;
            await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "retry", null));
            run = await ActorTick(run.Id);
        }
        run = await ActorTick(run.Id);
        Assert.Equal("commit", run.Phase);
        state = SceneVideoLoop.State(run);
        Assert.Equal(completedClip, JsonSerializer.Serialize(state.Clips[0]));
        Assert.Equal(actualId, state.Clips[1].Preview!.Extraction.Changes.Single(c => c.Property == "held_by").Value);
        Assert.Equal(plannedId, state.Clips[1].Preview!.Extraction.Changes.Single(c => c.Property == "note").Value);
        Assert.Single(renderer.Requests);
        for (var i = 0; i < 12 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Equal(2, renderer.Requests.Count);
        var workspace = await memory.GetAsync(run.WorkspaceId);
        var can = workspace.Entities.Single(e => e.Name == "Watering can");
        Assert.Contains(workspace.History, f => f.EntityId == can.Id && f.Property == "held_by" && f.RelatedEntityId == actualId);
        Assert.Equal(2, workspace.Prompts!.Count);
    }
    [Fact]
    public async Task Observed_ending_is_durable_and_guides_next_render_without_changing_story_facts()
    {
        var run = await ProductionRun(false);
        for (var i = 0; i < 20 && !(run.Phase == "prepare" && SceneVideoLoop.State(run).Current == 1); i++) run = await ActorTick(run.Id);
        var state = SceneVideoLoop.State(run);
        Assert.Equal(1, state.Current);
        var workspace = await memory.GetAsync(run.WorkspaceId);
        Assert.Equal(state.WorkspaceRevision, ScenePromptReducer.Revision(workspace));
        var observation = Assert.Single(await memory.ReadBoundariesAsync(run.WorkspaceId, state.Clips[0].ShotId));
        Assert.Equal("Entered greenhouse", observation.Ending.CompletedActions);
        Assert.Equal($"{run.Id}-1-1", observation.RenderKey);
        for (var i = 0; i < 12 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Null(renderer.Requests[0].BoundaryInstruction);
        Assert.Contains("Entered greenhouse", renderer.Requests[1].BoundaryInstruction);
        Assert.Contains("Do not replay completed", renderer.Requests[1].BoundaryInstruction);
        Assert.DoesNotContain("OBSERVED MOVEMENT", renderer.Requests[1].Prompt);
    }
    [Theory]
    [InlineData("recheck")]
    [InlineData("continue")]
    public async Task Uncertain_ending_waits_for_explicit_choice_without_rendering_next_clip(string choice)
    {
        critic.EndingStatus = "uncertain";
        var run = await ProductionRun(false);
        for (var i = 0; i < 20 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("boundary", run.Question!.Kind); Assert.Single(renderer.Requests);
        Assert.False(SceneVideoLoop.State(run).Clips[1].BoundaryBypass);
        critic.EndingStatus = "observed";
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, choice, null));
        for (var i = 0; i < 16 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status); Assert.Equal(2, renderer.Requests.Count);
        Assert.Equal(choice == "continue", SceneVideoLoop.State(run).Clips[1].BoundaryBypass);
        Assert.Contains(choice == "continue" ? "unverified" : "OBSERVED MOVEMENT", renderer.Requests[1].BoundaryInstruction);
    }
    [Fact]
    public async Task Inconsistent_motion_still_asks_and_does_not_submit_the_next_clip()
    {
        production.EndingMotion = new(0.4, "mixed", false);
        critic.EndingStatus = "observed";
        var run = await ProductionRun(false);
        for (var i = 0; i < 20 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("boundary", run.Question!.Kind);
        Assert.Single(renderer.Requests);
        Assert.Equal("uncertain", SceneVideoLoop.State(run).Clips[0].Boundary!.Ending.Status);
    }
    [Fact]
    public async Task Recheck_ignores_typed_words_and_does_not_render()
    {
        critic.EndingStatus = "uncertain";
        var run = await ProductionRun(false);
        for (var i = 0; i < 20 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("boundary", run.Question!.Kind);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "recheck", "use the last frame"));
        run = await ActorTick(run.Id);
        Assert.DoesNotContain("use the last frame", critic.LastPrompt);
        Assert.DoesNotContain(SceneVideoLoop.State(run).HumanNotes, n => n.Contains("last frame"));
        Assert.Single(renderer.Requests);
        Assert.NotEqual("observed", SceneVideoLoop.State(run).Clips[0].Boundary!.Ending.Status);
    }
    [Fact]
    public async Task Continue_ignores_typed_words_and_leaves_the_ending_unverified()
    {
        critic.EndingStatus = "uncertain";
        var run = await ProductionRun(false);
        for (var i = 0; i < 20 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        var ending = SceneVideoLoop.State(run).Clips[0].Boundary!.Ending.Status;
        Assert.Contains(run.Question!.Choices, c => c.Id == "prompt");
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "continue", "smoothly use the last frame"));
        run = await ActorTick(run.Id);
        for (var i = 0; i < 12 && renderer.Requests.Count < 2 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        var state = SceneVideoLoop.State(run);
        Assert.True(state.Clips[1].BoundaryBypass);
        Assert.Null(state.Clips[1].BoundaryNote);
        Assert.DoesNotContain(state.HumanNotes, n => n.Contains("last frame"));
        Assert.Contains("unverified", renderer.Requests[1].BoundaryInstruction);
        Assert.DoesNotContain("smoothly use the last frame", renderer.Requests[1].BoundaryInstruction);
        Assert.DoesNotContain("OBSERVED MOVEMENT", renderer.Requests[1].BoundaryInstruction);
        Assert.Equal(ending, state.Clips[0].Boundary!.Ending.Status);
    }
    [Fact]
    public async Task Transition_prompt_guides_the_next_clip_without_verifying_the_ending()
    {
        critic.EndingStatus = "uncertain";
        var run = await ProductionRun(false);
        for (var i = 0; i < 20 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        var ending = SceneVideoLoop.State(run).Clips[0].Boundary!.Ending.Status;
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "prompt", "  smoothly use the last frame  "));
        run = await ActorTick(run.Id);
        for (var i = 0; i < 12 && renderer.Requests.Count < 2 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        var state = SceneVideoLoop.State(run);
        Assert.True(state.Clips[1].BoundaryBypass);
        Assert.Equal("smoothly use the last frame", state.Clips[1].BoundaryNote);
        Assert.Contains("unverified", renderer.Requests[1].BoundaryInstruction);
        Assert.Contains("Creator transition prompt: smoothly use the last frame", renderer.Requests[1].BoundaryInstruction);
        Assert.Contains("last frame and scene memory", renderer.Requests[1].BoundaryInstruction);
        Assert.DoesNotContain("OBSERVED MOVEMENT", renderer.Requests[1].BoundaryInstruction);
        Assert.Equal(ending, state.Clips[0].Boundary!.Ending.Status);
    }
    [Fact]
    public async Task Empty_transition_prompt_stays_waiting()
    {
        critic.EndingStatus = "uncertain";
        var run = await ProductionRun(false);
        for (var i = 0; i < 20 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "prompt", "   "));
        run = await ActorTick(run.Id);
        Assert.Equal("waiting", run.Status);
        Assert.Equal("boundary", run.Question!.Kind);
        Assert.False(SceneVideoLoop.State(run).Clips[1].BoundaryBypass);
        Assert.Null(SceneVideoLoop.State(run).Clips[1].BoundaryNote);
        Assert.Single(renderer.Requests);
    }
    [Fact]
    public async Task Boundary_words_without_a_choice_are_not_applied()
    {
        critic.EndingStatus = "uncertain";
        var run = await ProductionRun(false);
        for (var i = 0; i < 20 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "", "use the last frame"));
        run = await ActorTick(run.Id);
        Assert.Equal("waiting", run.Status);
        Assert.Equal("boundary", run.Question!.Kind);
        Assert.False(SceneVideoLoop.State(run).Clips[1].BoundaryBypass);
        Assert.Null(SceneVideoLoop.State(run).Clips[1].BoundaryNote);
        Assert.DoesNotContain(SceneVideoLoop.State(run).HumanNotes, n => n.Contains("last frame"));
        Assert.Single(renderer.Requests);
    }
    [Fact]
    public async Task Stop_ignores_typed_words()
    {
        critic.EndingStatus = "uncertain";
        var run = await ProductionRun(false);
        for (var i = 0; i < 20 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "cancel", "use the last frame"));
        run = await ActorTick(run.Id);
        Assert.Equal("cancelled", run.Status);
        Assert.DoesNotContain("last frame", run.Summary);
        Assert.DoesNotContain(SceneVideoLoop.State(run).HumanNotes, n => n.Contains("last frame"));
        Assert.Single(renderer.Requests);
    }
    [Fact]
    public async Task Measured_speech_saves_confirmed_dialogue_and_leaves_planned_events_planned()
    {
        production.Speech = new("detected", "en", .98, "Hello my friend", "English speech", Words:
            [new SceneSpeechWord("Hello", 4, 5), new SceneSpeechWord("friend", 8, 9)]);
        var run = await SpeechRun();
        for (var i = 0; i < 40 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        var state = SceneVideoLoop.State(run);
        var shot = (await memory.GetAsync(run.WorkspaceId)).Prompts!.Single(p => p.Id == state.Clips[0].ShotId);
        var spoken = Assert.Single(shot.TimedEvents ?? [], e => e.Kind == "dialogue" && e.Status == "confirmed");
        Assert.Equal($"{run.Id}-1-1", spoken.TakeId);
        Assert.Equal("Hello my friend", spoken.Dialogue);
        Assert.Equal(4000, spoken.Timing.Start);
        Assert.Equal(9000, spoken.Timing.End);
        Assert.All(shot.TimedEvents!.Where(e => e.Id != spoken.Id), e => Assert.Equal("planned", e.Status));
        Assert.Equal(ScenePromptReducer.Revision(await memory.GetAsync(run.WorkspaceId)), state.WorkspaceRevision);
    }
    [Fact]
    public async Task Transition_concerns_require_review_and_only_replace_current_take_on_request()
    {
        var run = await ProductionRun(false);
        for (var i = 0; i < 20 && !(run.Phase == "prepare" && SceneVideoLoop.State(run).Current == 1); i++) run = await ActorTick(run.Id);
        var original = JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]);
        critic.Status = "concerns";
        for (var i = 0; i < 8 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("continuity", run.Question!.Kind); Assert.Equal(2, renderer.Requests.Count);
        Assert.Contains(run.Question.Choices, c => c.Id == "regenerate");
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "recheck", null));
        run = await ActorTick(run.Id); run = await ActorTick(run.Id);
        Assert.Equal("waiting", run.Status); Assert.Equal(2, renderer.Requests.Count);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "regenerate", null));
        run = await ActorTick(run.Id);
        Assert.Null(SceneVideoLoop.State(run).Clips[1].Boundary);
        critic.Status = "passed";
        for (var i = 0; i < 12 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status); Assert.Equal(3, renderer.Requests.Count);
        Assert.Equal($"{run.Id}-2-1", renderer.Requests[2].ReplacesJobKey);
        Assert.Equal($"{run.Id}-1-1", renderer.Requests[2].PreviousJobKey);
        Assert.Equal(original, JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]));
        Assert.Equal(2, (await memory.ReadBoundariesAsync(run.WorkspaceId, $"{run.Id}-2")).Count);
    }
    [Fact]
    public async Task Visual_replacement_preserves_earlier_approved_audio_and_requires_new_audio_review()
    {
        var run = await ProductionRun(false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run); state.AudioEnabled = true;
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Audio enabled");
        for (var i = 0; i < 25 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("clip-audio-review", run.Question!.Kind);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
        run = await ActorTick(run.Id);
        var approved = JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]);
        critic.Status = "concerns";
        for (var i = 0; i < 12 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("continuity", run.Question!.Kind);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "regenerate", null));
        run = await ActorTick(run.Id); critic.Status = "passed";
        for (var i = 0; i < 12 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("clip-audio-review", run.Question!.Kind);
        state = SceneVideoLoop.State(run);
        Assert.Equal(approved, JsonSerializer.Serialize(state.Clips[0]));
        Assert.Equal("version-1", state.Clips[0].ApprovedAudioVersion);
        Assert.Null(state.Clips[1].ApprovedAudioVersion);
        Assert.Equal(3, renderer.Requests.Count); Assert.Empty(production.Deliveries);
        Assert.Single(production.AudioPlan!.Approved!);
    }
    [Fact]
    public async Task Planning_progress_is_persisted_once_without_publishing_model_text()
    {
        var run = await ProductionRun();
        for (var i = 0; i < 3; i++) run = await ActorTick(run.Id);
        var events = await runs.EventsAsync(run.Id);
        Assert.Contains(events, e => e.Agent == "Planner" && e.Message.Contains("1/2 sections checked"));
        Assert.Single(events.Where(e => e.Message.Contains("Checking the final scene relationships")));
        Assert.DoesNotContain(events, e => e.Message.Contains("private model text"));
        Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task Legacy_waiting_planner_gets_recovery_choices_without_starting_model_work()
    {
        var run = await ProductionRun();
        for (var i = 0; i < 3; i++) run = await ActorTick(run.Id);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        lease.Run.Status = "waiting";
        lease.Run.Question = new("old", "retry", "Retry this step", [new("retry", "Retry this step")]);
        await runs.SaveAsync(lease, "test", "waiting", "Old question");
        var calls = interpreter.HistorySizes.Count;
        run = await ActorTick(run.Id);
        Assert.Equal("planning-retry", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == "reset-plan");
        Assert.Equal(calls, interpreter.HistorySizes.Count); Assert.Equal(0, interpreter.Resets);
        Assert.Null(await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors));
    }
    [Fact]
    public async Task Explicit_planning_reset_restarts_only_failed_shot()
    {
        var run = await ProductionRun();
        for (var i = 0; i < 3; i++) run = await ActorTick(run.Id);
        var first = JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]);
        interpreter.NextError = new ScenePromptInterpretationException("invalid", "fake", "prompt",
            [new(3, [ScenePromptDiagnostics.Issue("prompt", "invalid_plan", "$", "invalid")])]);
        run = await ActorTick(run.Id);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "reset-plan", null));
        run = await ActorTick(run.Id); run = await ActorTick(run.Id);
        Assert.Equal("review", run.Question!.Kind); Assert.Equal(1, interpreter.Resets);
        Assert.Equal(first, JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]));
        Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task Continue_plan_advances_past_failed_scene_check_with_basic_cast_links()
    {
        var run = await ProductionRun();
        for (var i = 0; i < 3; i++) run = await ActorTick(run.Id);
        var first = JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]);
        interpreter.NextError = new ScenePromptInterpretationException("invalid", "fake", "prompt",
            [new(3, [ScenePromptDiagnostics.Issue("prompt", "invalid_relationship", "changes[0]", "invalid")])]);
        run = await ActorTick(run.Id);
        Assert.Equal("planning-retry", run.Question!.Kind);
        Assert.Equal("continue-plan", run.Question.Choices[0].Id);
        Assert.True(run.Question.Choices[0].Recommended);
        Assert.False(string.IsNullOrWhiteSpace(run.Question.Choices[0].RecommendationReason));
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "continue-plan", null));
        run = await ActorTick(run.Id);
        Assert.Equal("review", run.Question!.Kind);
        Assert.Equal("prepare", run.Phase);
        Assert.Equal(1, interpreter.Resets);
        Assert.Null(SceneVideoLoop.State(run).PlanProblem);
        Assert.NotNull(SceneVideoLoop.State(run).Clips[1].Preview);
        Assert.Equal(first, JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]));
        Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task PlanRecovery_deadline_defers_without_a_question_then_pauses_after_bounded_retries()
    {
        var run = await ProductionRun();
        for (var i = 0; i < 3; i++) run = await ActorTick(run.Id);
        options.CurrentValue.PlanCheckTimeoutSeconds = .05;
        interpreter.WaitForCancellation = true;
        for (var retry = 1; retry <= 2; retry++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal("running", run.Status);
            Assert.Null(run.Question);
            var recovery = SceneVideoLoop.State(run).PlanRecovery!;
            Assert.Equal(retry, recovery.Attempt);
            Assert.Equal(2, recovery.Limit);
            Assert.Equal(2, recovery.ClipNumber);
            Assert.Equal("continuity", recovery.Step);
            Assert.Equal(run.DueAt, recovery.RetryAt);
            Assert.True(run.DueAt > DateTimeOffset.UtcNow);
            Assert.Null(await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors));
            MakeDue(run.Id);
        }
        run = await ActorTick(run.Id);
        Assert.Equal("waiting", run.Status); Assert.Equal("plan-review", run.Phase);
        Assert.Contains("time limit", run.Question!.Prompt);
        Assert.Contains("3 times", run.Question.Prompt);
        Assert.Equal("retry", run.Question.Choices[0].Id);
        Assert.True(run.Question.Choices[0].Recommended);
        Assert.Null(SceneVideoLoop.State(run).PlanRecovery);
        Assert.Equal(1, SceneVideoLoop.State(run).ReviewIndex);
        Assert.Null(await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors));
        Assert.Empty(renderer.Requests);
        interpreter.WaitForCancellation = false;
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "retry", null));
        await ActorTick(run.Id);
        run = await ActorTick(run.Id);
        Assert.Equal("review", run.Question!.Kind);
        Assert.Empty(renderer.Requests);
    }

    [Theory]
    [InlineData("section_timeout")]
    [InlineData("continuity_timeout")]
    [InlineData("preview_timeout")]
    [InlineData("queue_timeout")]
    [InlineData("transport")]
    [InlineData("busy")]
    public async Task PlanRecovery_resumes_only_the_failed_shot_and_keeps_review(string code)
    {
        var run = await ProductionRun();
        for (var i = 0; i < 3; i++) run = await ActorTick(run.Id);
        var first = JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]);
        interpreter.NextError = code switch {
            "busy" => new HttpRequestException("private", null, System.Net.HttpStatusCode.TooManyRequests),
            "transport" => new HttpRequestException("private"),
            _ => new ScenePromptInterpretationException("private", "test", "prompt",
                [new(1, [ScenePromptDiagnostics.Issue("prompt", code, "$", "private")])])
        };
        run = await ActorTick(run.Id);
        Assert.Null(run.Question);
        Assert.NotNull(SceneVideoLoop.State(run).PlanRecovery);
        Assert.DoesNotContain("private", run.Summary);
        MakeDue(run.Id);
        run = await ActorTick(run.Id); // Reopens the durable run store.
        var saved = SceneVideoLoop.State(run);
        Assert.Equal("review", run.Question!.Kind);
        Assert.Equal(0, run.Failures);
        Assert.Null(saved.PlanRecovery); Assert.Null(saved.PlanProblem);
        Assert.Equal(first, JsonSerializer.Serialize(saved.Clips[0]));
        Assert.Equal(2, interpreter.HistorySizes.Count);
        Assert.Equal(0, interpreter.Resets);
        Assert.Empty(renderer.Requests);
    }

    [Fact]
    public async Task PlanRecovery_cancel_prevents_a_scheduled_retry()
    {
        var run = await ProductionRun();
        for (var i = 0; i < 3; i++) run = await ActorTick(run.Id);
        interpreter.NextError = new TimeoutException();
        run = await ActorTick(run.Id);
        Assert.NotNull(SceneVideoLoop.State(run).PlanRecovery);
        await runs.CancelAsync(run.Id);
        MakeDue(run.Id);
        Assert.Null(await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors));
        Assert.Empty(renderer.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PlanRecovery_never_retries_deterministic_or_mixed_failures(bool rejected)
    {
        var run = await ProductionRun();
        for (var i = 0; i < 3; i++) run = await ActorTick(run.Id);
        interpreter.NextError = rejected
            ? new HttpRequestException("private", null, System.Net.HttpStatusCode.BadRequest)
            : new ScenePromptInterpretationException("private", "test", "prompt",
                [new(1, [ScenePromptDiagnostics.Issue("prompt", "section_timeout", "$", "private"),
                    ScenePromptDiagnostics.Issue("prompt", "invalid_relationship", "$", "private")])]);
        run = await ActorTick(run.Id);
        Assert.Equal("planning-retry", run.Question!.Kind);
        Assert.Null(SceneVideoLoop.State(run).PlanRecovery);
        Assert.DoesNotContain("private", run.Question.Prompt);
        Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task Exhausted_semantic_repairs_pause_once_and_allow_revising_only_failed_shot()
    {
        var run = await ProductionRun();
        for (var i = 0; i < 3; i++) run = await ActorTick(run.Id);
        var first = JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]);
        interpreter.NextError = new ScenePromptInterpretationException("secret provider body", "fake", "prompt",
            [new(3, [ScenePromptDiagnostics.Issue("prompt", "invalid_change", "continuity.changes[0]", "secret")])]);
        run = await ActorTick(run.Id);
        Assert.Equal("waiting", run.Status); Assert.Equal(1, run.Failures);
        var problem = SceneVideoLoop.State(run).PlanProblem!;
        Assert.Equal(2, problem.ClipNumber); Assert.Equal("Final continuity check", problem.Stage);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(problem));
        Assert.Contains(run.Question!.Choices, c => c.Id == "revise-shot");
        Assert.Null(await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors));
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "revise-shot", null));
        run = await ActorTick(run.Id);
        Assert.Equal("waiting", run.Status); Assert.Equal(0, interpreter.Resets);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "revise-shot", "The traveller places the parcel on the counter."));
        run = await ActorTick(run.Id); run = await ActorTick(run.Id);
        Assert.Equal("review", run.Question!.Kind); Assert.Equal(1, interpreter.Resets);
        Assert.Equal(first, JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]));
        Assert.Equal("The traveller places the parcel on the counter.", SceneVideoLoop.State(run).Clips[1].Prompt);
        Assert.Null(SceneVideoLoop.State(run).PlanProblem); Assert.Empty(renderer.Requests);
    }
    [Theory]
    [InlineData("invalid_participants", "valid participant")]
    [InlineData("invalid_plan", "inconsistent plan")]
    [InlineData("section_timeout", "took too long")]
    public async Task Failed_review_preserves_checked_clips_and_restarts_at_failed_clip(string code, string message)
    {
        var run = await ProductionRun();
        for (var i = 0; i < 3; i++) run = await ActorTick(run.Id); // project, plan, first clip review
        var state = SceneVideoLoop.State(run);
        Assert.Equal(1, state.ReviewIndex);
        var checkedClip = JsonSerializer.Serialize(state.Clips[0]);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        state.MaxAttempts = 1;
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Ready");
        interpreter.NextError = new ScenePromptInterpretationException("private upstream information", "fake", "prompt",
            [new(3, [ScenePromptDiagnostics.Issue("prompt", code, "events[0]", "private upstream information")])]);
        run = await ActorTick(run.Id);
        Assert.Equal("waiting", run.Status);
        Assert.Contains(message, run.Question!.Prompt);
        Assert.DoesNotContain("connection", run.Question.Prompt);
        Assert.DoesNotContain("private upstream", run.Question.Prompt);
        Assert.Equal(1, SceneVideoLoop.State(run).ReviewIndex);
        Assert.Equal(checkedClip, JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]));
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "retry", null));
        run = await ActorTick(run.Id); // reply
        run = await ActorTick(run.Id); // only second clip is interpreted
        Assert.Equal("review", run.Question!.Kind);
        Assert.Equal(0, interpreter.Resets);
        Assert.Equal(2, interpreter.HistorySizes.Count);
        Assert.Equal(checkedClip, JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]));
        Assert.Empty((await memory.GetAsync(run.WorkspaceId)).Entities);
        Assert.Empty(renderer.Requests);
    }

    [Theory]
    [InlineData("concerns")]
    [InlineData("unavailable")]
    [InlineData("uncertain")]
    public async Task Visual_concerns_pause_without_rerender_and_explicit_acceptance_resumes(string status)
    {
        critic.Status = status;
        var run = await ProductionRun(review: false);
        for (var i = 0; i < 15 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("continuity", run.Question!.Kind); Assert.Single(renderer.Requests); Assert.Empty(production.Deliveries);
        var question = run.Question.Id;
        await runs.ReplyAsync(run.Id, run.Revision, new(question, null, "I watched it"));
        run = await ActorTick(run.Id); Assert.Equal("waiting", run.Status); Assert.Single(renderer.Requests);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runs.ReplyAsync(run.Id, run.Revision, new(question, "accept", null)));
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "accept", null));
        critic.Status = "passed";
        for (var i = 0; i < 15 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status); Assert.Equal(2, renderer.Requests.Count); Assert.Single(production.Deliveries);
    }
    [Fact]
    public async Task Cancelling_visual_review_preserves_clip_and_never_assembles_or_renders_next()
    {
        critic.Status = "concerns";
        var run = await ProductionRun(false);
        for (var i = 0; i < 15 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "cancel", null));
        run = await ActorTick(run.Id);
        Assert.Equal("cancelled", run.Status); Assert.NotNull(SceneVideoLoop.State(run).Clips[0].VideoUrl);
        Assert.Single(renderer.Requests); Assert.Empty(production.Deliveries);
    }
    [Theory]
    [InlineData("improved", true)]
    [InlineData("original", true)]
    [InlineData("original", false)]
    public async Task Audio_engineer_and_director_checkpoint_report_and_wait_for_explicit_choice(string choice, bool available)
    {
        var run = await ProductionRun(false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run); state.AudioEnabled = true;
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Ready");
        production.AudioAvailable = available;
        run = await ReachFinalAudioReview(run);
        Assert.Equal("audio-review", run.Question!.Kind);
        Assert.Equal(available, run.Question.Choices.Any(c => c.Id == "improved"));
        Assert.Empty(production.Deliveries);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, null, "Please keep my dialogue"));
        run = await ActorTick(run.Id);
        Assert.Equal("waiting", run.Status); Assert.Empty(production.Deliveries);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "retry", null));
        for (var i = 0; i < 4; i++) run = await ActorTick(run.Id);
        Assert.Equal("audio-review", run.Question!.Kind);
        Assert.Equal(2, production.AudioCalls); Assert.Equal(2, renderer.Requests.Count);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, choice, null));
        run = await ActorTick(run.Id); run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status); Assert.Equal(choice, production.AudioChoice);
        Assert.Single(production.Deliveries);
        var events = await runs.EventsAsync(run.Id);
        Assert.Contains(events, e=>e.Agent == "Audio Engineer");
        Assert.Contains(events, e=>e.Agent == "Director" && e.Kind == "waiting");
        // Audio phases: Director ↔ Audio Engineer only; Director never calls audio tools.
        var audioRoutes = events.Where(e => e.Route != null && e.Route.Phase is "audio-plan" or "audio-process" or "audio-review").Select(e => e.Route!).ToList();
        Assert.NotEmpty(audioRoutes);
        Assert.All(audioRoutes, r => Assert.True(
            (r.From == "Director" && r.To == "Audio Engineer") ||
            (r.From == "Audio Engineer" && r.To == "Director") ||
            (r.FromKind == "tool" && r.From is "Audio production" or "Speech inspection") ||
            (r.ToKind == "tool" && r.To is "Audio production" or "Speech inspection") ||
            (r.From == "Audio Engineer" && r.ToKind is "llm" or "tool") ||
            (r.To == "Audio Engineer" && r.FromKind is "llm" or "tool"),
            r.From + " → " + r.To));
        Assert.DoesNotContain(events, e => e.Route is { From: "Director", To: "Audio production" or "Speech inspection" });
    }
    private async Task<AgentRun> SpeechRun(string expected = "en")
    {
        var run = await ProductionRun(false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run); state.SpeechReviewEnabled = true;
        state.ExpectedSpeechLanguage = expected;
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease,"test","ready","Speech enabled");
        return (await runs.GetAsync(run.Id))!;
    }
    [Fact]
    public async Task Native_H3_tags_reach_renderer_and_matching_language_does_not_hide_changed_words()
    {
        planner.Spoken = "The traveller says: \"Do not cross the bridge.\"";
        production.Speech = new("detected","en",.99,"Do cross the bridge.","English speech");
        var run = await SpeechRun();
        for(var i=0;i<25 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("speech-review",run.Question!.Kind);
        Assert.Contains("do not match",run.Question.Prompt);
        var speech = SceneVideoLoop.State(run).Clips[0].Speech!;
        Assert.Equal("Do cross the bridge.", speech.Transcript);
        Assert.Contains(speech.Issues!, issue => issue.Length == 0 && issue.Reason.Contains("not"));
        var request=Assert.Single(renderer.Requests);
        Assert.Contains("<d>[English] Do not cross the bridge.</d>",request.Prompt);
        Assert.Contains("verbatim and in order",request.SpeechInstruction);
        Assert.False(SceneVideoLoop.State(run).Clips[0].SpeechAccepted);
        // Explicit retry changes only this take, with the corrected words and a new durable key.
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"english","The traveller says: \"Stay here.\""));
        run=await ActorTick(run.Id);
        production.Speech=new("detected","en",.99,"Stay here.","English speech");
        run=await ActorTick(run.Id);
        Assert.Equal(2,renderer.Requests.Count);
        Assert.Contains("<d>[English] Stay here.</d>",renderer.Requests[1].Prompt);
        Assert.DoesNotContain("<d>[English] Do not cross the bridge.</d>",renderer.Requests[1].Prompt);
        Assert.NotEqual(renderer.Keys[0],renderer.Keys[1]);
    }
    [Fact]
    public async Task Matching_non_English_speech_continues_without_forcing_English()
    {
        production.Speech = new("detected","fa",.97,"سلام دوست من","Persian speech");
        var run = await SpeechRun("fa");
        for (var i=0;i<30 && !run.IsTerminal && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("completed",run.Status); Assert.Equal(2,renderer.Requests.Count);
        Assert.All(renderer.Requests,r=>Assert.Contains("Persian",r.SpeechInstruction));
    }
    [Fact]
    public async Task Speech_mismatch_waits_and_corrects_only_current_clip_with_a_new_key()
    {
        production.Speech = new("detected","fa",.98,"سلام دوست من","Persian speech");
        var run=await SpeechRun();
        for (var i=0;i<20 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("speech-review",run.Question!.Kind); Assert.Single(renderer.Requests);
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,null,"Please fix this"));
        run=await ActorTick(run.Id); Assert.Equal("waiting",run.Status); Assert.Single(renderer.Requests);
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question!.Id,"english","Say hello to my friend."));
        run=await ActorTick(run.Id);
        var state=SceneVideoLoop.State(run);
        Assert.Equal(0,state.Current); Assert.Equal(2,state.Clips[0].RenderAttempt);
        Assert.Equal($"{run.Id}-1-1",state.Clips[0].ReplacesJobKey);
        production.Speech=new("detected","en",.98,"Hello my friend","English speech");
        for (var i=0;i<30 && !run.IsTerminal && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("completed",run.Status); Assert.Equal(3,renderer.Requests.Count);
        Assert.Contains("Say hello",renderer.Requests[1].SpeechInstruction);
        Assert.Equal($"{run.Id}-1-1",renderer.Requests[1].ReplacesJobKey);
        Assert.Equal($"{run.Id}-1-2",renderer.Requests[2].PreviousJobKey);
    }
    [Fact]
    public async Task Ununderstood_transcripts_require_a_human_even_with_matching_language()
    {
        audio.Understood=false;
        var run=await SpeechRun();
        for (var i=0;i<20 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("speech-review",run.Question!.Kind);
        Assert.Contains("could not confidently understand",run.Question.Prompt);
        Assert.Single(renderer.Requests);
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"recheck",null));
        run=await ActorTick(run.Id); run=await ActorTick(run.Id);
        Assert.Equal("waiting",run.Status); Assert.Single(renderer.Requests);
    }
    [Fact]
    public async Task Ambiguous_story_language_asks_before_render_and_honors_human_language()
    {
        var run=await SpeechRun("auto");
        // Seed a prompt that actually requests speech without naming its language.
        var lease=(await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state=SceneVideoLoop.State(lease.Run);
        state.Input=state.Input with { Prompt="A traveller crosses a bridge and greets the watchman." };
        lease.Run.State=JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease,"test","ready","Speech prompt seeded");
        for(var i=0;i<5 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("speech-intent",run.Question!.Kind); Assert.Empty(renderer.Requests);
        audio.Language="es";
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"correct","Spanish. Say Hola amigo."));
        run=await ActorTick(run.Id);
        Assert.Equal("es",SceneVideoLoop.State(run).ExpectedSpeechLanguage);
        Assert.Equal("plan",run.Phase); Assert.Empty(renderer.Requests);
        run=await ActorTick(run.Id);
        Assert.Contains("Spanish",planner.Clarifications);
    }

    [Theory]
    [InlineData("Smoothly zoom into the moon. The video should be only 5 seconds.")]
    [InlineData("Smoothly zoom into the moon, and the words \"Cynelo\" appear inscribed inside a heart on its surface.")]
    [InlineData("A fox watches the moonflower bloom without speech.")]
    public async Task Visual_only_prompt_without_speech_skips_language_confirmation_and_sets_none(string promptText)
    {
        var run = await SpeechRun("auto");
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.Input = state.Input with { Prompt = promptText };
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Visual-only prompt seeded");

        // Advance through project -> speech-intent -> plan: must NEVER ask speech-intent.
        for (var i = 0; i < 6 && run.Phase is "project" or "speech-intent"; i++)
            run = await ActorTick(run.Id);

        Assert.NotEqual("waiting", run.Status);
        Assert.Null(run.Question);
        Assert.Equal("none", SceneVideoLoop.State(run).ExpectedSpeechLanguage);
        Assert.Equal("plan", run.Phase);
    }
    [Fact]
    public async Task Speech_quality_corrections_stop_after_two_new_takes()
    {
        production.Speech=new("uncertain",null,.2,"","Speech is unclear");
        var run=await SpeechRun();
        for(var attempt=0;attempt<3;attempt++) {
            for(var i=0;i<25 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
            Assert.Equal("speech-review",run.Question!.Kind);
            Assert.Equal(attempt+1,renderer.Requests.Count);
            if(attempt==2) {
                Assert.DoesNotContain(run.Question.Choices,c=>c.Id is "english" or "none" or "correct");
                Assert.Contains(run.Question.Choices,c=>c.Id=="accept");
            } else {
                await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"english",null));
                run=await ActorTick(run.Id);
            }
        }
    }
    [Fact]
    public async Task Director_persists_and_uses_the_requested_project_across_actor_restarts()
    {
        var run=await ProductionRun(false);
        var lease=(await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state=SceneVideoLoop.State(lease.Run);
        var project=Guid.NewGuid().ToString("N");
        state.Input=state.Input with { ProjectId=project };
        lease.Run.State=JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease,"test","ready","Project captured");
        for(var i=0;i<25 && !run.IsTerminal;i++) run=await ActorTick(run.Id);
        Assert.Equal("completed",run.Status);
        Assert.Equal(project,production.RequestedProject);
        Assert.Equal(project,SceneVideoLoop.State(run).ProjectId);
        Assert.All(renderer.Requests,r=>Assert.Equal(project,r.ProjectId));
    }
    [Fact]
    public async Task Continue_replace_slot_forwards_final_mix_to_project_and_render()
    {
        var run = await ProductionRun(false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.StoryId = "story"; state.StoryName = "Replace slot";
        state.Input = state.Input with { StoryMode = "continue", ReplaceClipIndex = 2, ContinuityMedia = "final",
            ProjectId = Guid.NewGuid().ToString("N") };
        lease.Run.Phase = "project";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Replace slot ready");
        for (var i = 0; i < 30 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Equal(2, production.RequestedReplaceClipIndex);
        Assert.Equal("final", production.RequestedContinuityMedia);
        Assert.Null(production.RequestedKeepLaterClips);
        Assert.NotEmpty(renderer.Requests);
        Assert.All(renderer.Requests, r => {
            Assert.Equal("final", r.ContinuityMedia);
            Assert.Equal(2 + (r.ClipNumber - 1), r.ReplaceClipIndex);
            Assert.Null(r.KeepLaterClips);
        });
        Assert.Equal(2, renderer.Requests[0].ReplaceClipIndex);
    }
    [Fact]
    public async Task Continue_keep_later_replace_forwards_to_project_and_render()
    {
        var run = await ProductionRun(false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.StoryId = "story"; state.StoryName = "Keep later replace";
        state.Input = state.Input with { StoryMode = "continue", ReplaceClipIndex = 2, ContinuityMedia = "final",
            KeepLaterClips = true, ProjectId = Guid.NewGuid().ToString("N") };
        lease.Run.Phase = "project";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Keep later ready");
        for (var i = 0; i < 30 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Equal(2, production.RequestedReplaceClipIndex);
        Assert.Equal("final", production.RequestedContinuityMedia);
        Assert.True(production.RequestedKeepLaterClips);
        Assert.NotEmpty(renderer.Requests);
        Assert.All(renderer.Requests, r => {
            Assert.Equal("final", r.ContinuityMedia);
            Assert.Equal(2 + (r.ClipNumber - 1), r.ReplaceClipIndex);
            Assert.True(r.KeepLaterClips);
        });
    }

    [Fact]
    public async Task Replace_clip1_keep_later_loads_clip2_opening_anchor_and_scopes_clip2_entities()
    {
        var run = await ProductionRun(false);
        // Seed a 3-clip story in Scene Memory where Clip 2 introduces "Marina".
        var ws = await memory.GetAsync(run.WorkspaceId);
        ws = await memory.ApplyPromptAsync(ws.Id, new("prior-shot-1", ScenePromptReducer.Revision(ws),
            "Defect opening shot", "Clip 1", "plan-model", new([], [], []), DurationSeconds: 5));
        ws = await memory.ApplyPromptAsync(ws.Id, new("prior-shot-2", ScenePromptReducer.Revision(ws),
            "Marina steps onto the misty pier holding a brass compass", "Clip 2", "plan-model",
            new([new("marina", "Marina", "Character")], [], []), DurationSeconds: 5));
        ws = await memory.ApplyPromptAsync(ws.Id, new("prior-shot-3", ScenePromptReducer.Revision(ws),
            "Marina looks out across the lighthouse beam", "Clip 3", "plan-model", new([], [], []), DurationSeconds: 5));

        production.FilmClipCount = 3;
        production.Anchors[2] = new SceneAnchorEvidence(
            Slot: 2,
            DurationSeconds: 5,
            Prompt: "Marina steps onto the misty pier holding a brass compass",
            SceneTakeId: "take-2",
            Frames: ["f1", "f2", "f3"],
            Opening: new(["o1", "o2", "o3"], [0.0, 0.5, 1.0]),
            OpeningCamera: new("dolly-in", 0.0, 0.0, 0.04, "slow", 0.91, true));
        critic.ObservedOpening = new SceneBoundaryState(
            "observed",
            "Marina standing at the edge of the misty pier",
            "Stepping forward calmly",
            "Brass compass in right hand",
            "Arrived at pier entrance",
            "Medium tracking shot",
            new SceneCameraTrack("dolly-in", "slow push toward pier", "slow", "medium shot", "Ease gently into the pier edge framing."));

        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.StoryId = "story";
        state.StoryName = "Replace clip 1";
        state.WorkspaceRevision = ScenePromptReducer.Revision(ws);
        state.Input = state.Input with
        {
            Prompt = "Replace clip 1 so it leads smoothly into clip 2 using Scene Memory.",
            StoryMode = "continue",
            TotalSeconds = 5,
            ClipSeconds = 5,
            ReplaceClipIndex = 1,
            ContinuityMedia = "final",
            KeepLaterClips = true,
            ProjectId = Guid.NewGuid().ToString("N")
        };
        lease.Run.Phase = "project";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Replace clip 1 ready");

        for (var i = 0; i < 30 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Contains(2, production.RequestedAnchorSlots);
        Assert.Equal(1, critic.OpeningCalls);
        Assert.Null(planner.LastPriorBoundary);
        Assert.NotNull(planner.LastNextAnchor);
        Assert.Equal(2, planner.LastNextAnchor!.FilmSlot);
        Assert.Contains("Marina", planner.ContextNames);
        var rendered = Assert.Single(renderer.Requests);
        Assert.Equal(1, rendered.ReplaceClipIndex);
        Assert.True(rendered.KeepLaterClips);
        Assert.NotNull(rendered.BoundaryInstruction);
        Assert.DoesNotContain("CONTINUE THE OBSERVED MOVEMENT", rendered.BoundaryInstruction);
        Assert.Contains("TARGET ENDING ANCHOR (FOLLOWING CLIP 2 OPENING)", rendered.BoundaryInstruction);
        Assert.Contains("Marina standing at the edge of the misty pier", rendered.BoundaryInstruction);
    }

    [Theory]
    [InlineData("Keep the bird perched.", true)]
    [InlineData("A newer direction.", false)]
    public async Task Retake_memory_checkpoint_preserves_newer_edits_without_redelivery(string latest, bool alreadySaved)
    {
        var run = await ProductionRun(false);
        var ws = await memory.GetAsync(run.WorkspaceId);
        ws = await memory.ApplyPromptAsync(ws.Id, new("shot", ScenePromptReducer.Revision(ws),
            "A robot observes a bird.", "Shot 1", "plan-model", new([], [], [])));
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.WorkspaceRevision = ScenePromptReducer.Revision(ws);
        state.Retake = new("shot", null, null, null, 5, 0, 1);
        state.Input = state.Input with { RetakeId = "take-1", ReplaceClipIndex = 1, RetakeInstruction = "Keep the bird perched." };
        state.FinalVideoUrl = "/api/agctor/render/jobs/run-1-1/video";
        lease.Run.Phase = "remember-retake";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "running", "Replacement delivered");
        await memory.SaveRetakeInstructionAsync(ws.Id, "shot", state.WorkspaceRevision, latest);

        run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Contains(alreadySaved ? "is saved" : "was not saved", run.Summary);
        Assert.Equal(latest, Assert.Single((await memory.GetAsync(ws.Id)).Prompts!).RetakeInstruction);
        Assert.Empty(production.Deliveries);
        Assert.Empty(renderer.Requests);
    }

    [Theory]
    [InlineData("passed", "passed")]
    [InlineData("concerns", "concerns")]
    [InlineData(null, "uncertain")]
    public async Task Creator_check_requires_its_own_visual_verdict(string? verdict, string expected)
    {
        var client = new TracedClientFactory(request =>
        {
            var json = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Contains("creatorCheck", json.RootElement.GetProperty("format").GetProperty("required").ToString());
            var response = new {
                status = "passed", summary = "Smooth camera.", transitionStatus = "not_applicable", concerns = Array.Empty<string>(),
                creatorCheck = verdict == null ? null : new FilmFinding(verdict, verdict == "passed" ? "Bird visible." : "Bird disappeared.")
            };
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new {
                message = new { content = JsonSerializer.Serialize(response) }
            })) };
        });
        var result = await new OllamaSceneVideoCritic(client).CheckAsync("CREATOR RETAKE DIRECTION\nKeep the bird visible.",
            new SceneVideoEvidence(["first", "middle", "last"]), null, default);
        Assert.Equal(expected, result.Status);
        if (expected != "passed") Assert.Contains("Correction check", result.Summary);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Regenerating_a_retake_prioritizes_the_creator_over_conflicting_frames_and_uses_a_fresh_take(bool legacy, bool conflict)
    {
        const string instruction = "Keep the bird perched on the robot's hand.";
        var run = await ProductionRun(false);
        var ws = await memory.GetAsync(run.WorkspaceId);
        ws = await memory.ApplyPromptAsync(ws.Id, new("active", ScenePromptReducer.Revision(ws),
            "Reveal the city.", "Active", "model", new([], [], []), DurationSeconds: 5));
        production.Retake = new("active", null, null, "ending", 5, 0, .5);
        production.Anchors[2] = new(Slot: 2, DurationSeconds: 5, Prompt: "A wide view", SceneTakeId: "next",
            Frames: ["a", "b", "c"], Opening: new(["a", "b", "c"], [0, .3, .6]));
        critic.Status = "concerns";
        critic.Framing = new(conflict, "Track the visible perch in one smooth arc.");
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.WorkspaceRevision = ScenePromptReducer.Revision(ws);
        state.Input = state.Input with { RetakeId = "original", TotalSeconds = 5, ClipSeconds = 5, ReplaceClipIndex = 1,
            ContinuityMedia = "original", KeepLaterClips = true, ProjectId = Guid.NewGuid().ToString("N") };
        if (legacy) state.HumanNotes.Add("Regenerate this clip · keep earlier clips\n" + instruction);
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Retake ready");
        for (var i = 0; i < 30 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("continuity", run.Question!.Kind);
        if (legacy)
        {
            var updated = SceneVideoLoop.State(run);
            updated.Clips.Single().TransitionCorrection = "The camera moved; " + instruction;
            // Simulate a previous host's review data through the existing durable run.
            run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "regenerate", null));
            var pending = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
            pending.Run.State = JsonSerializer.SerializeToElement(updated);
            await runs.SaveAsync(pending, "test", "running", "Resume the saved review");
        }
        else run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "regenerate", instruction));
        critic.Status = "passed";
        for (var i = 0; i < 30 && !run.IsTerminal && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Equal(2, renderer.Requests.Count);
        var request = renderer.Requests.Last();
        Assert.StartsWith("CREATOR RETAKE DIRECTION\n" + instruction, request.BoundaryInstruction!.TrimStart());
        Assert.Contains("one smooth arc", request.BoundaryInstruction);
        Assert.Equal(conflict, request.RelaxClosingAnchor == true);
        Assert.Equal(!conflict, request.BoundaryInstruction.Contains("TARGET ENDING ANCHOR"));
        Assert.Equal(renderer.Keys.First(), request.ReplacesJobKey);
        Assert.NotEqual(renderer.Keys.First(), renderer.Keys.Last());
        Assert.Equal(renderer.Keys.Last(), SceneVideoLoop.State(run).Clips.Single().ProviderJobId);
        Assert.Contains(instruction, critic.LastPrompt);
        Assert.Equal(instruction, (await memory.GetAsync(ws.Id)).Prompts!.Single().RetakeInstruction);
    }

    [Fact]
    public async Task Retake_instruction_is_scoped_normalized_and_part_of_request_identity()
    {
        const string id = "scene-video-chain";
        var definitions = JsonSerializer.Deserialize<ScenarioCatalogDocument>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Config", "agctor-scenarios.json")), JsonSerializerOptions.Web)!;
        var catalog = new Moq.Mock<IScenarioCatalog>();
        catalog.Setup(c => c.Get(id)).Returns(definitions.Scenarios.Single(s => s.Id == id));
        var scenario = new SceneVideoScenario(catalog.Object, memory, runs, Moq.Mock.Of<ISceneVideoTopologyCatalog>());
        Task<AgentRun> Start(StartSceneVideoRun input) => scenario.StartAsync(id, input, default);

        var workspace = await memory.CreateAsync("Retake");
        var request = new StartSceneVideoRun(Guid.NewGuid().ToString(), workspace.Id, "Saved shot", 10, 10,
            ReviewPlan: false, NarrationMode: "native", ProjectId: Guid.NewGuid().ToString("N"),
            ReplaceClipIndex: 4, ContinuityMedia: "original", KeepLaterClips: true, RetakeId: "take-4",
            RetakeInstruction: "  Keep the bird perched.  ");
        await Assert.ThrowsAsync<ArgumentException>(() => Start(request with { RetakeId = null }));
        await Assert.ThrowsAsync<ArgumentException>(() => Start(request with { RetakeInstruction = new string('x', 501) }));
        var run = await Start(request);
        Assert.Equal("Keep the bird perched.", SceneVideoLoop.State(run).Input.RetakeInstruction);
        Assert.Equal(run.Id, (await Start(request with { RetakeInstruction = "Keep the bird perched." })).Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Start(request with { RetakeInstruction = "Fly away." }));

        var blank = request with { RequestId = Guid.NewGuid().ToString(), WorkspaceId = (await memory.CreateAsync("Blank")).Id, RetakeInstruction = "  " };
        var noDirection = await Start(blank);
        Assert.Null(SceneVideoLoop.State(noDirection).Input.RetakeInstruction);
        Assert.Equal(noDirection.Id, (await Start(blank with { RetakeInstruction = null })).Id);
    }

    [Fact]
    public async Task Visual_critic_can_read_the_next_opening_through_the_real_production_route()
    {
        var run = await ProductionRun(false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var client = new TracedClientFactory(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.EndsWith("/anchor-evidence", request.RequestUri!.AbsolutePath);
            return new(System.Net.HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(
                new SceneAnchorEvidence(5, 10, null, "next", ["a","b","c"], new(["hands down","b","c"], [0,.5,1]))) };
        });
        var service = new HttpSceneVideoProduction(client, new TracedOptionsMonitor("http://cynelo.test/api/agctor/render"));
        using (SceneVideoTrace.Begin(runs, lease, SceneVideoRoles.VisualCritic, NullLogger.Instance))
        {
            var evidence = await service.AnchorEvidenceAsync(run.Id, "project", 5, "original", default);
            Assert.Equal("hands down", evidence?.Opening?.Frames.First());
            using var http = client.CreateClient("SceneVideoProduction");
            await Assert.ThrowsAsync<InvalidOperationException>(() => http.GetAsync("http://cynelo.test/api/agctor/render/jobs/key"));
        }
        Assert.Contains(await runs.EventsAsync(run.Id), e => e.Route is { From: SceneVideoRoles.VisualCritic, To: "Frame sampler" });
    }

    [Theory]
    [InlineData("passed", "completed", null, null)]
    [InlineData("passed", "completed", "Keep the bird visible on the raised hand through the final frame.", null, true)]
    [InlineData("passed", "completed", "Keep Cyno’s right hand raised with the bird visibly perched on his open palm throughout. His left arm hangs naturally beside his body, with its hand clearly visible as the camera pulls back. Preserve the city reveal, lighting, character design, and smooth camera movement. Maintain these details through the final frame.", null, true)]
    [InlineData("passed", "completed", "Keep the bird on the robot’s hand through the final frame.", null, true)]
    [InlineData("passed", "completed", "Keep the bird perched throughout the first second. Then let it go.", null)]
    [InlineData("passed", "completed", null, "Keep the bird perched throughout the entire clip.", true)]
    [InlineData("passed", "completed", "Keep the bird visible for the first second, then let it fly away by the final frame.", null)]
    [InlineData("passed", "completed", "Make the wire invisible throughout the entire clip.", null)]
    [InlineData("concerns", "waiting", null, null)]
    [InlineData("passed", "completed", "Keep the bird on the robot’s hand.", null)]
    [InlineData("passed", "completed", null, "Keep the bird perched.")]
    [InlineData("passed", "completed", "Keep both feet on the hand.", "Let the bird go.")]
    [InlineData("concerns", "waiting", "Keep the bird visible.", "Let the bird go.")]
    public async Task Retake_reuses_selected_memory_without_replanning_or_expanding_the_film(
        string review, string status, string? instruction, string? saved, bool protectEnding = false)
    {
        var run = await ProductionRun(false);
        var ws = await memory.GetAsync(run.WorkspaceId);
        foreach (var id in new[] { "opening", "superseded", "ending", "active" })
            ws = await memory.ApplyPromptAsync(ws.Id, new(id, ScenePromptReducer.Revision(ws),
                $"Traveler walking past the {id} gate", id, "plan-model", new([], [], []), DurationSeconds: 5));
        if (saved != null) ws = await memory.SaveRetakeInstructionAsync(ws.Id, "active", ScenePromptReducer.Revision(ws), saved);
        production.Retake = new("active", "opening", "opening-key", "ending", 5, 1d / 3, 2d / 3);
        critic.Status = review;
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.WorkspaceRevision = ScenePromptReducer.Revision(ws);
        state.Input = state.Input with
        {
            RetakeId = "take-2", RetakeInstruction = instruction, TotalSeconds = 5, ClipSeconds = 5, ReplaceClipIndex = 2,
            ContinuityMedia = "original", KeepLaterClips = true, ProjectId = Guid.NewGuid().ToString("N")
        };
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Retake ready");
        for (var i = 0; i < 30 && !run.IsTerminal && run.Status != "waiting"; i++)
            run = await ActorTick(run.Id);
        Assert.Equal(status, run.Status);
        var rendered = Assert.Single(renderer.Requests);
        Assert.Equal("active", rendered.ShotId);
        Assert.Equal(2, rendered.ReplaceClipIndex);
        Assert.Contains(3, production.RequestedAnchorSlots);
        Assert.Equal(protectEnding, rendered.RelaxClosingAnchor == true);
        Assert.Equal(!protectEnding, rendered.BoundaryInstruction!.Contains("TARGET ENDING ANCHOR"));
        if (protectEnding)
            Assert.Contains(SceneVideoLoop.State(run).DirectorDecisions, d => d.Phase == "retake-framing");
        var prompts = (await memory.GetAsync(ws.Id)).Prompts!;
        Assert.Equal(4, prompts.Count);
        Assert.All(prompts.Where(p => p.Id != "active"), p => Assert.Null(p.RetakeInstruction));
        var active = prompts.Single(p => p.Id == "active");
        Assert.Equal("Traveler walking past the active gate", active.Prompt);
        Assert.Equal(status == "completed" ? instruction ?? saved : saved, active.RetakeInstruction);
        if ((instruction ?? saved) is { } correction)
        {
            Assert.DoesNotContain(correction, rendered.Prompt);
            Assert.StartsWith("CREATOR RETAKE DIRECTION\n" + correction, rendered.BoundaryInstruction!.TrimStart());
            Assert.Contains("physical contact", rendered.BoundaryInstruction);
            Assert.Contains("final frame", rendered.BoundaryInstruction);
            Assert.Contains(correction, critic.LastPrompt);
            if (instruction != null && saved != null) Assert.DoesNotContain(saved, rendered.BoundaryInstruction);
        }
        else Assert.DoesNotContain("CREATOR RETAKE DIRECTION", rendered.BoundaryInstruction);
        if (status == "waiting") Assert.Equal("continuity", run.Question!.Kind);
        else Assert.Single(production.Deliveries);
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("paused")]
    [InlineData("custom")]
    [InlineData("changed")]
    [InlineData("unverified")]
    [InlineData("revised")]
    public async Task Replacement_recovery_never_replans_the_stock_bridge_or_discards_real_direction(string scenario)
    {
        var run = await ProductionRun();
        var ws = await memory.GetAsync(run.WorkspaceId);
        foreach (var id in new[] { "intro", "superseded", "outro", "active" })
            ws = await memory.ApplyPromptAsync(ws.Id, new(id, ScenePromptReducer.Revision(ws),
                $"Traveler walking through the {id} gate", id, "test", new([], [], []), DurationSeconds: 10));
        production.Retake = scenario == "unverified" ? null :
            new("active", "intro", "opening-key", "outro", 10, 1d / 3, 2d / 3, "take-2");
        production.Anchors[3] = new(3, 10, "Ending", "take-3", ["frame"],
            Opening: new(["a", "b", "c"], [0, .25, .5]));
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.WorkspaceRevision = ScenePromptReducer.Revision(ws);
        state.FilmClipCount = 3;
        state.AudioEnabled = true;
        state.ProjectId = "project";
        state.Input = state.Input with {
            Prompt = scenario == "custom" ? "Change the camera to a close-up" :
                "Replace clip 2 so it bridges smoothly from clip 1 into clip 3 using Scene Memory.",
            ProjectId = "project", ReplaceClipIndex = 2, KeepLaterClips = true, TotalSeconds = 10, ClipSeconds = 10,
            NarrationMode = "native"
        };
        lease.Run.Phase = "plan";
        if (scenario != "fresh")
        {
            // Saved by a previous release, after all sections timed out in final verification.
            state.HumanNotes.Add(scenario == "revised" ? "Revise this shot\nUse a close-up" :
                "Retry failed check · keep checked sections");
            state.Clips = [new() { ShotId = "uncommitted", Prompt = "Old draft", DurationSeconds = 10 }];
            state.ReviewWorkspace = ws;
            lease.Run.Phase = "plan-review";
            lease.Run.Status = "waiting";
            lease.Run.Question = new("previous", "planning-retry", "Retry failed check", [new("retry", "Retry failed check")]);
        }
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Saved");
        if (scenario == "changed")
            await memory.UpdatePromptMetadataAsync(ws.Id, "active", "external change", null, null);
        run = (await runs.GetAsync(run.Id))!;
        if (scenario != "fresh")
            await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "retry", null));
        for (var i = 0; i < 18; i++)
        {
            run = await ActorTick(run.Id);
            if (run.IsTerminal || run.Status == "waiting") break;
        }
        if (scenario is "custom" or "revised")
        {
            Assert.Equal("review", run.Question!.Kind);
            Assert.Equal(0, production.RecoveryCalls);
            Assert.NotEmpty(interpreter.HistorySizes);
            Assert.Empty(renderer.Requests);
            return;
        }
        Assert.Empty(interpreter.HistorySizes);
        Assert.Equal(0, critic.OpeningCalls);
        Assert.Equal(0, production.AudioCalls);
        Assert.Equal(4, (await memory.GetAsync(ws.Id)).Prompts!.Count);
        if (scenario is "changed" or "unverified")
        {
            Assert.Equal("waiting", run.Status);
            Assert.Empty(renderer.Requests);
            Assert.Empty(production.Deliveries);
            return;
        }
        Assert.Equal("completed", run.Status);
        Assert.Equal(1, production.RecoveryCalls);
        Assert.Equal("active", Assert.Single(renderer.Requests).ShotId);
        Assert.Equal("take-2", SceneVideoLoop.State(run).Input.RetakeId);
        Assert.Equal((2, "original", true), production.LastFinishReplace);
        Assert.Single(production.Deliveries);
    }

    [Fact]
    public async Task Replace_clip2_keep_later_bridges_clip1_ending_and_clip3_opening_anchors()
    {
        var run = await ProductionRun(false);
        var ws = await memory.GetAsync(run.WorkspaceId);
        ws = await memory.ApplyPromptAsync(ws.Id, new("prior-shot-1", ScenePromptReducer.Revision(ws),
            "Traveler enters the misty garden", "Clip 1", "plan-model", new([], [], []), DurationSeconds: 5));
        ws = await memory.ApplyPromptAsync(ws.Id, new("prior-shot-2", ScenePromptReducer.Revision(ws),
            "Defect middle shot", "Clip 2", "plan-model", new([], [], []), DurationSeconds: 5));
        ws = await memory.ApplyPromptAsync(ws.Id, new("prior-shot-3", ScenePromptReducer.Revision(ws),
            "Traveler opens the glass greenhouse door", "Clip 3", "plan-model", new([], [], []), DurationSeconds: 5));
        await memory.SaveBoundaryAsync(ws.Id, new SceneBoundaryObservation(
            "prior-shot-1", "prev-1-1", DateTimeOffset.UtcNow, "vision", [3.5, 4.25, 4.95],
            new("observed", "Traveler pausing beside stone path", "Stepping forward", "Lantern in hand", "Entered garden", "Wide shot"),
            MediaDurationSeconds: 5));

        production.FilmClipCount = 3;
        production.Anchors[3] = new SceneAnchorEvidence(
            Slot: 3,
            DurationSeconds: 5,
            Prompt: "Traveler opens the glass greenhouse door",
            SceneTakeId: "take-3",
            Frames: ["f1", "f2", "f3"],
            Opening: new(["o1", "o2", "o3"], [0.0, 0.5, 1.0]),
            OpeningCamera: new("pan-right", 0.05, 0.0, 0.0, "slow", 0.90, true));
        critic.ObservedOpening = new SceneBoundaryState(
            "observed",
            "Traveler hand resting on glass greenhouse handle",
            "Pushing door open",
            "Lantern in left hand",
            "Reached greenhouse entrance",
            "Medium shot");

        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.StoryId = "story";
        state.StoryName = "Replace clip 2";
        state.WorkspaceRevision = ScenePromptReducer.Revision(ws);
        state.Input = state.Input with
        {
            Prompt = "Traveler walks smoothly along the garden path toward the greenhouse.",
            StoryMode = "continue",
            TotalSeconds = 5,
            ClipSeconds = 5,
            ReplaceClipIndex = 2,
            ContinuityMedia = "final",
            KeepLaterClips = true,
            ProjectId = Guid.NewGuid().ToString("N")
        };
        lease.Run.Phase = "project";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Replace clip 2 ready");

        for (var i = 0; i < 30 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Contains(3, production.RequestedAnchorSlots);
        Assert.NotNull(planner.LastPriorBoundary);
        Assert.Equal("prior-shot-1", planner.LastPriorBoundary!.ShotId);
        Assert.NotNull(planner.LastNextAnchor);
        Assert.Equal(3, planner.LastNextAnchor!.FilmSlot);
        var rendered = Assert.Single(renderer.Requests);
        Assert.Equal(2, rendered.ReplaceClipIndex);
        Assert.True(rendered.KeepLaterClips);
        Assert.NotNull(rendered.BoundaryInstruction);
        Assert.Contains("CONTINUE THE OBSERVED MOVEMENT", rendered.BoundaryInstruction);
        Assert.Contains("Traveler pausing beside stone path", rendered.BoundaryInstruction);
        Assert.Contains("TARGET ENDING ANCHOR (FOLLOWING CLIP 3 OPENING)", rendered.BoundaryInstruction);
        Assert.Contains("Traveler hand resting on glass greenhouse handle", rendered.BoundaryInstruction);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Continue_replace_slot_with_audio_forwards_intent_to_audio_and_finish(bool keepLater)
    {
        var run = await ProductionRun(false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.AudioEnabled = true;
        state.StoryId = "story"; state.StoryName = "Replace slot audio";
        state.Input = state.Input with { StoryMode = "continue", TotalSeconds = 15, ClipSeconds = 15,
            ReplaceClipIndex = 2, ContinuityMedia = "final", KeepLaterClips = keepLater,
            ProjectId = Guid.NewGuid().ToString("N") };
        lease.Run.Phase = "project";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Replace slot audio ready");
        run = await ReachFinalAudioReview(run);
        Assert.Equal("audio-review", run.Question!.Kind);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "improved", null));
        for (var i = 0; i < 10 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Equal(2, production.RequestedReplaceClipIndex);
        Assert.Equal("final", production.RequestedContinuityMedia);
        Assert.Equal(keepLater, production.RequestedKeepLaterClips);
        Assert.Equal((2, "final", keepLater), production.LastClipAudioReplace);
        Assert.Equal((2, "final", keepLater), production.LastAudioReplace);
        Assert.Equal((2, "final", keepLater), production.LastFinishReplace);
    }

    [Fact]
    public async Task Clip_audio_process_conflict_offers_keep_original_not_word_timing_and_completes_without_loop()
    {
        var run = await ProductionRun(false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.AudioEnabled = true;
        state.StoryId = "story"; state.StoryName = "Stuck replace clip";
        state.Input = state.Input with { StoryMode = "continue", TotalSeconds = 15, ClipSeconds = 15,
            ReplaceClipIndex = 2, ContinuityMedia = "final", KeepLaterClips = true,
            ProjectId = Guid.NewGuid().ToString("N") };
        lease.Run.Phase = "project";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Replace clip ready");
        production.ClipAudioError = new SceneRenderInterventionException(HttpSceneVideoProduction.ConflictMessage("wrong_clip"), "wrong_clip");

        for (var i = 0; i < 30 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("clip-audio-process", run.Phase);
        Assert.Equal("retry", run.Question!.Kind);
        Assert.Equal("wrong_clip", run.Question.Code);
        Assert.DoesNotContain(run.Question.Choices, c => c.Id == "continue");
        Assert.Equal(new[] { "retry", "keep-original", "cancel" }, run.Question.Choices.Select(c => c.Id));

        var previewCalls = production.PreviewCalls;
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "keep-original", null));
        for (var i = 0; i < 15 && !run.IsTerminal; i++) run = await ActorTick(run.Id);

        Assert.Equal("completed", run.Status);
        Assert.Equal(previewCalls, production.PreviewCalls);
        Assert.Equal(0, production.AudioCalls);
        Assert.Equal("original", production.AudioChoice);
        Assert.Single(production.Deliveries);
        Assert.Equal((2, "final", true), production.LastFinishReplace);
    }

    [Fact]
    public async Task Audio_process_conflict_offers_keep_original_not_word_timing_and_advances_to_finish()
    {
        var run = await ProductionRun(false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.AudioEnabled = true;
        state.StoryId = "story"; state.StoryName = "Final audio conflict";
        state.Input = state.Input with { StoryMode = "continue", TotalSeconds = 15, ClipSeconds = 15,
            ReplaceClipIndex = 2, ContinuityMedia = "final", ProjectId = Guid.NewGuid().ToString("N") };
        lease.Run.Phase = "project";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Ready");
        production.AudioError = new SceneRenderInterventionException(HttpSceneVideoProduction.ConflictMessage("film_changed"), "film_changed");

        for (var i = 0; i < 40; i++) {
            run = await ActorTick(run.Id);
            if (run.Status != "waiting") continue;
            if (run.Question!.Kind == "clip-audio-review") {
                await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
                continue;
            }
            break;
        }

        Assert.Equal("audio-process", run.Phase);
        Assert.Equal("retry", run.Question!.Kind);
        Assert.Equal("film_changed", run.Question.Code);
        Assert.Equal(1, SceneVideoLoop.State(run).Current);
        Assert.DoesNotContain(run.Question.Choices, c => c.Id == "continue");
        Assert.Equal(new[] { "retry", "keep-original", "cancel" }, run.Question.Choices.Select(c => c.Id));

        var audioCalls = production.AudioCalls;
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "keep-original", null));
        for (var i = 0; i < 10 && !run.IsTerminal; i++) run = await ActorTick(run.Id);

        Assert.Equal("completed", run.Status);
        Assert.Equal(audioCalls, production.AudioCalls);
        Assert.Equal("original", production.AudioChoice);
        Assert.Single(production.Deliveries);
    }

    [Fact]
    public async Task Project_phase_conflict_does_not_offer_word_timing_skip()
    {
        var run = await ProductionRun(false);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.AudioEnabled = true;
        state.StoryId = "story"; state.StoryName = "Project conflict";
        state.Input = state.Input with { StoryMode = "continue", TotalSeconds = 15, ClipSeconds = 15,
            ReplaceClipIndex = 2, ContinuityMedia = "final", ProjectId = Guid.NewGuid().ToString("N") };
        lease.Run.Phase = "project";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Ready");
        production.ProjectError = new SceneRenderInterventionException(HttpSceneVideoProduction.ConflictMessage("project_conflict"), "project_conflict");

        run = await ActorTick(run.Id);
        Assert.Equal("project", run.Phase);
        Assert.Equal("waiting", run.Status);
        Assert.Equal("retry", run.Question!.Kind);
        Assert.Equal("project_conflict", run.Question.Code);
        Assert.DoesNotContain(run.Question.Choices, c => c.Id == "continue");
        Assert.Equal(new[] { "retry", "cancel" }, run.Question.Choices.Select(c => c.Id));
    }

    [Fact]
    public async Task Unavailable_visual_review_does_not_block_speech_and_neither_approval_skips_the_other()
    {
        critic.Throw = true; production.Speech = new("uncertain",null,.1,"unclear","Speech is unclear");
        var run = await SpeechRun();
        for(var i=0;i<30 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("continuity",run.Question!.Kind);
        Assert.NotNull(SceneVideoLoop.State(run).Clips[0].Speech);
        Assert.Equal(1,production.SpeechCalls);
        Assert.Single(renderer.Requests);
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"accept",null));
        run=await ActorTick(run.Id);
        Assert.Equal("speech-review",run.Question!.Kind);
        Assert.Equal("waiting",run.Status);
        Assert.Equal(0,SceneVideoLoop.State(run).Current);
        Assert.Equal(1,production.SpeechCalls); // Cached independently; no second inspection on approval.
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"accept",null));
        run=await ActorTick(run.Id);
        Assert.Equal(1,SceneVideoLoop.State(run).Current);
        Assert.Single(renderer.Requests);
    }
    [Fact]
    public async Task Untimed_speech_offers_skip_timing_and_continues_without_another_inspect()
    {
        // Detected language without word clocks: continue without timing must not re-prompt forever.
        critic.Throw = true;
        production.Speech = new("uncertain", null, .2, "hmm unclear", "Speech is unclear");
        var run = await SpeechRun();
        for (var i = 0; i < 30 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("continuity", run.Question!.Kind);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "accept", null));
        run = await ActorTick(run.Id);
        Assert.Equal("speech-review", run.Question!.Kind);
        Assert.Equal(SceneSpeechTiming.Untimed, SceneVideoLoop.State(run).Clips[0].Speech!.TimingStatus);
        Assert.Contains(run.Question.Choices, c => c.Id == "skip-timing");
        Assert.Contains("Word timing is unavailable", run.Question.Prompt);
        var calls = production.SpeechCalls;
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "skip-timing", null));
        run = await ActorTick(run.Id);
        var clip = SceneVideoLoop.State(run).Clips[0];
        Assert.Equal(SceneSpeechTiming.Skipped, clip.Speech!.TimingStatus);
        Assert.True(clip.SpeechAccepted);
        Assert.Equal("keep-original", clip.AudioDecision);
        Assert.Equal(1, SceneVideoLoop.State(run).Current);
        Assert.Equal(calls, production.SpeechCalls);
    }
    [Fact]
    public async Task Project_attention_retry_offers_continue_and_regenerate_not_retry_only()
    {
        // Durable Cynelo 409 → retry question must include continue/regenerate (CLRM-48 sheet), not Retry alone.
        var workspace = await memory.CreateAsync("Project attention timing");
        var speech = SceneSpeechTiming.Normalize(new("uncertain", null, .2, "hmm unclear", "Speech is unclear"));
        var state = new SceneVideoState {
            Input = new("prompt", workspace.Id, "A traveller arrives home.", 15, 15),
            WorkspaceRevision = ScenePromptReducer.Revision(workspace), Model = "fake",
            SpeechReviewEnabled = true, ExpectedSpeechLanguage = "en", ProductionEnabled = true,
            Clips = [new SceneVideoClip {
                ShotId = "shot-1", DurationSeconds = 15, Status = "completed",
                VisualAccepted = true, ChecksVersion = 1, Speech = speech,
                VideoUrl = "https://cynelo.test/clip.mp4"
            }]
        };
        var choices = new AgentChoice[] {
            new("retry", "Retry this step"), new("continue", "Continue without word timing"),
            new("regenerate", "Regenerate this clip"), new("cancel", "Stop here") };
        var run = await runs.CreateAsync(new() {
            RequestId = Guid.NewGuid().ToString(), RequestHash = "project-attention", WorkspaceId = workspace.Id,
            Workflow = "scene-video", ScenarioId = "scene-video-chain", Phase = "speech-check", Status = "waiting",
            Question = new("q-retry", "retry", HttpSceneVideoProduction.ConflictMessage(null), choices),
            State = JsonSerializer.SerializeToElement(state)
        });
        Assert.Equal(new[] { "retry", "continue", "regenerate", "cancel" }, run.Question!.Choices.Select(c => c.Id));
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "continue", null));
        run = await ActorTick(run.Id);
        Assert.Equal(SceneSpeechTiming.Skipped, SceneVideoLoop.State(run).Clips[0].Speech!.TimingStatus);
        Assert.True(SceneVideoLoop.State(run).Clips[0].SpeechAccepted);
    }
    [Fact]
    public async Task Visual_acceptance_requires_separate_audio_choice_even_after_machine_pass_and_restart()
    {
        critic.Throw = true;
        production.Speech = new("detected","en",.99,"Hello my friend","English speech");
        var run = await SpeechRun();
        for(var i=0;i<30 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("continuity",run.Question!.Kind);
        Assert.True(SceneVideoLoop.State(run).Clips[0].SpeechVerified);
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"accept",null));
        run=await ActorTick(run.Id); // ActorTick recreates runtime and store each time.
        Assert.Equal("speech-review",run.Question!.Kind);
        Assert.Equal(0,SceneVideoLoop.State(run).Current); Assert.Single(renderer.Requests);
        Assert.True(SceneVideoLoop.State(run).Clips[0].AudioReviewRequired);
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,null,"The speech still sounds wrong."));
        run=await ActorTick(run.Id);
        Assert.Equal("waiting",run.Status); Assert.Equal(0,SceneVideoLoop.State(run).Current);
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question!.Id,"recheck",null));
        run=await ActorTick(run.Id); run=await ActorTick(run.Id);
        Assert.Equal(2,production.SpeechCalls); Assert.Equal("speech-review",run.Question!.Kind);
        Assert.Equal(0,SceneVideoLoop.State(run).Current); Assert.Single(renderer.Requests);
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"accept",null));
        run=await ActorTick(run.Id);
        Assert.Equal(1,SceneVideoLoop.State(run).Current);
        Assert.Equal("keep-original",SceneVideoLoop.State(run).Clips[0].AudioDecision);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Clip_audio_preview_waits_for_approval_survives_restart_and_retries_without_video(bool available)
    {
        critic.Throw=true; production.Speech=new("uncertain",null,.1,"gibberish","Unclear speech");
        var run=await SpeechRun();
        var lease=(await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state=SceneVideoLoop.State(lease.Run); state.AudioEnabled=true;
        state.Input=state.Input with {NarrationMode="dedicated"};
        lease.Run.State=JsonSerializer.SerializeToElement(state); await runs.SaveAsync(lease,"test","ready","Narration enabled");
        for(var i=0;i<30 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question!.Id,"approve",null));
        run=await ActorTick(run.Id);
        for(var i=0;i<30 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("continuity",run.Question!.Kind);
        Assert.False(SceneVideoLoop.State(run).Clips[0].SpeechAccepted);
        production.PreviewAvailable=available;
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"accept",null));
        run=await ActorTick(run.Id);
        Assert.Equal("clip-audio-plan",run.Phase);
        for(var i=0;i<10 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("clip-audio-review",run.Question!.Kind);
        Assert.Equal(available,run.Question.Choices.Any(c=>c.Id=="approve"));
        Assert.Equal(0,SceneVideoLoop.State(run).Current); Assert.Single(renderer.Requests);
        var question=run.Question.Id;
        await runs.ReplyAsync(run.Id,run.Revision,new(question,null,"Please make speech clear"));
        run=await ActorTick(run.Id);
        Assert.Equal("waiting",run.Status); Assert.Equal(1,production.PreviewCalls);
        Assert.Null(SceneVideoLoop.State(run).Clips[0].ApprovedAudioVersion);
        production.PreviewAvailable=true;
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question!.Id,"retry",null));
        run=await ActorTick(run.Id);
        for(var i=0;i<10 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal(2,production.PreviewCalls); Assert.Single(renderer.Requests);
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question!.Id,"approve",null));
        run=await ActorTick(run.Id);
        Assert.Equal(1,SceneVideoLoop.State(run).Current);
        Assert.Equal("version-1",SceneVideoLoop.State(run).Clips[0].ApprovedAudioVersion);
        Assert.False(SceneVideoLoop.State(run).Clips[0].SpeechAccepted);
        Assert.Single(renderer.Requests); Assert.Empty(production.Deliveries);
    }
    private async Task<AgentRun> ReachFinalAudioReview(AgentRun run)
    {
        for(var i=0;i<80;i++) {
            run=await ActorTick(run.Id);
            if(run.Status!="waiting") continue;
            if(run.Question!.Kind!="clip-audio-review") return run;
            await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"approve",null));
        }
        throw new InvalidOperationException("Audio review did not finish");
    }
    [Fact]
    public async Task Dedicated_narration_is_approved_before_render_and_does_not_rerender_bad_native_speech()
    {
        var run=await SpeechRun();
        var lease=(await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state=SceneVideoLoop.State(lease.Run); state.AudioEnabled=true;
        state.Input=state.Input with { NarrationMode="dedicated" };
        lease.Run.State=JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease,"test","ready","Narration enabled");
        production.Speech=new("uncertain",null,.1,"","Bad native speech");
        for(var i=0;i<30 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("review",run.Question!.Kind); Assert.Empty(renderer.Requests);
        Assert.All(SceneVideoLoop.State(run).Clips,c=>Assert.Equal("A journey begins.",c.NarrationText));
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"approve",null));
        run=await ActorTick(run.Id);
        run=await ReachFinalAudioReview(run);
        Assert.Equal("audio-review",run.Question!.Kind);
        Assert.Equal(2,renderer.Requests.Count);
        Assert.All(renderer.Requests,r=>Assert.Contains("added separately",r.SpeechInstruction));
        Assert.Equal(new[]{"A journey begins.","A journey begins."},production.AudioPlan!.Narration!.Scripts);
        Assert.Empty(production.Deliveries);
        Assert.Equal(new[]{"version-1","version-2"}, production.AudioPlan!.Approved!.Select(x=>x.Version));
        Assert.All(SceneVideoLoop.State(run).Clips,c=>Assert.NotNull(c.ApprovedAudioVersion));
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"improved",null));
        run=await ActorTick(run.Id); run=await ActorTick(run.Id);
        Assert.Equal("completed",run.Status); Assert.Equal(2,renderer.Requests.Count);
    }

    [Fact]
    public async Task Visual_review_keep_visuals_and_skip_audio_skips_audio_and_finishes_with_original_audio()
    {
        critic.Status = "concerns";
        production.Speech = new("uncertain", null, .2, "unclear words", "Speech is unclear");
        var run = await NativeAudioSpeechRun(expected: "en", seconds: 15);
        for (var i = 0; i < 30 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("continuity", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == "accept-skip-audio" && c.Label == "Keep visuals · skip audio");

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "accept-skip-audio", null));
        for (var i = 0; i < 15 && !run.IsTerminal; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("completed", run.Status);
        var state = SceneVideoLoop.State(run);
        Assert.True(state.Clips[0].VisualAccepted);
        Assert.True(state.Clips[0].Accepted);
        Assert.True(state.Clips[0].KeepOriginalAudio);
        Assert.Equal("keep-original", state.Clips[0].AudioDecision);
        Assert.Equal("original", production.AudioChoice);
        Assert.Equal(0, production.PreviewCalls);
        Assert.Equal(0, production.AudioCalls);
        Assert.Single(production.Deliveries);
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Existing_clip_can_switch_to_narration_without_resubmitting_video(bool hasOriginalScript, bool cloud)
    {
        const string original = "Every evening, she climbs these stairs. Beyond the shore, someone is still finding their way home.";
        if (hasOriginalScript) planner.Spoken = "EXT. LIGHTHOUSE. (NARRATION: " + original + ")";
        production.CloudNarration = cloud;
        var run=await SpeechRun();
        var lease=(await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state=SceneVideoLoop.State(lease.Run); state.AudioEnabled=true;
        lease.Run.State=JsonSerializer.SerializeToElement(state); await runs.SaveAsync(lease,"test","ready","Audio enabled");
        production.Speech=new("uncertain",null,.1,"","Unclear speech");
        for(var i=0;i<30 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("speech-review",run.Question!.Kind);
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"narration",null));
        run=await ActorTick(run.Id); run=await ActorTick(run.Id);
        Assert.Equal("narration-review",run.Question!.Kind); Assert.Single(renderer.Requests);
        Assert.Equal(hasOriginalScript ? original : "A journey begins.", SceneVideoLoop.State(run).Clips[0].NarrationText);
        if (hasOriginalScript) Assert.Equal("", SceneVideoLoop.State(run).Clips[1].NarrationText);
        Assert.Equal(cloud, run.Question.Choices.Any(c => c.Id == "approve-cloud"));
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,cloud ? "approve-cloud" : "approve",null));
        run=await ActorTick(run.Id);
        Assert.Equal("narration-background",run.Question!.Kind);
        Assert.Equal(cloud,run.Question.Choices.Any(c=>c.Id=="matching" && c.Disabled != true));
        if (!cloud) await Assert.ThrowsAsync<ArgumentException>(()=>runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"matching",null)));
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,cloud ? "matching" : "preserve",null));
        run=await ActorTick(run.Id);
        Assert.Equal(0,SceneVideoLoop.State(run).Current); Assert.Single(renderer.Requests);
        Assert.Equal("clip-audio-plan",run.Phase);
        for(var i=0;i<10 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("clip-audio-review",run.Question!.Kind);
        Assert.Equal(cloud ? "eleven_multilingual_v2" : "kokoro", production.AudioPlan!.Narration!.Model);
        Assert.Equal(cloud ? "configured" : "af_heart", production.AudioPlan.Narration.Voice);
        Assert.Equal(0.2, production.AudioPlan.Narration.Windows![0].StartSeconds);
        Assert.Null(production.AudioPlan.Narration.Windows[0].TargetSeconds);
        Assert.Null(production.AudioPlan.Narration.Windows[0].PaceOverride);
        Assert.Equal(cloud ? "matching" : null, production.AudioPlan.BackgroundMusic);
        Assert.Equal(1,SceneVideoLoop.State(run).Clips[0].RenderAttempt);
        Assert.Contains(run.Question.Choices,c=>c.Id=="balance");
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"balance","{\"speechDb\":-3,\"musicDb\":-6,\"continuousMusic\":true}"));
        run=await ActorTick(run.Id);
        for(var i=0;i<10 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("clip-audio-review",run.Question!.Kind);
        Assert.Equal(new SceneAudioMix(-3,-6),production.AudioPlan!.Mix);
        Assert.True(production.AudioPlan.ContinuousMusic);
        Assert.Single(renderer.Requests);
        Assert.Equal(hasOriginalScript ? original : "A journey begins.", production.AudioPlan.Narration!.Scripts[0]);
        if (cloud) {
            Assert.Contains(run.Question.Choices,c=>c.Id=="music");
            await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"music",null));
            run=await ActorTick(run.Id);
            Assert.Equal("narration-background",run.Question!.Kind);
            await runs.ReplyAsync(run.Id,run.Revision,new(run.Question.Id,"matching-clean",null));
            run=await ActorTick(run.Id);
            for(var i=0;i<10 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
            Assert.Equal("clean",production.AudioPlan!.MusicProfile);
            Assert.Single(renderer.Requests);
            await runs.ReplyAsync(run.Id,run.Revision,new(run.Question!.Id,"music",null));
            run=await ActorTick(run.Id);
            await runs.ReplyAsync(run.Id,run.Revision,new(run.Question!.Id,"preserve",null));
            run=await ActorTick(run.Id);
            for(var i=0;i<10 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
            Assert.Equal("clip-audio-review",run.Question!.Kind);
            Assert.Null(production.AudioPlan!.BackgroundMusic);
            Assert.Equal(original,SceneVideoLoop.State(run).Clips[0].NarrationText);
            Assert.Single(renderer.Requests);
        }

    }
    [Fact]
    public async Task Dedicated_narration_does_not_silently_translate_another_requested_language()
    {
        var run=await SpeechRun("fa");
        var lease=(await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state=SceneVideoLoop.State(lease.Run); state.AudioEnabled=true; state.Input=state.Input with { NarrationMode="dedicated" };
        lease.Run.State=JsonSerializer.SerializeToElement(state); await runs.SaveAsync(lease,"test","ready","Audio enabled");
        for(var i=0;i<20 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        Assert.Equal("narration-language",run.Question!.Kind); Assert.Empty(renderer.Requests);
        Assert.Equal("fa",SceneVideoLoop.State(run).ExpectedSpeechLanguage);
    }
    [Fact]
    public async Task Legacy_visual_wait_gets_speech_observation_without_consuming_human_approval()
    {
        critic.Status="uncertain";
        var existing=await SpeechRun();
        for(var i=0;i<30 && existing.Status!="waiting";i++) existing=await ActorTick(existing.Id);
        var state=SceneVideoLoop.State(existing); state.Clips[0].Speech=null; state.Clips[0].ChecksVersion=0;
        await runs.CancelAsync(existing.Id); // Free the workspace before seeding a legacy checkpoint.
        var old=await runs.CreateAsync(new() { RequestId=Guid.NewGuid().ToString(),RequestHash="legacy",WorkspaceId=existing.WorkspaceId,
            Workflow="scene-video",ScenarioId=existing.ScenarioId,Status="waiting",Phase="critic",Question=existing.Question,State=JsonSerializer.SerializeToElement(state) });
        var calls=production.SpeechCalls;
        old=await ActorTick(old.Id);
        Assert.Equal("waiting",old.Status); Assert.Equal("review-wait",old.Phase);
        Assert.Equal(existing.Question!.Id,old.Question!.Id);
        Assert.Equal(calls+1,production.SpeechCalls);
        Assert.False(SceneVideoLoop.State(old).Clips[0].VisualAccepted);
        Assert.NotNull(SceneVideoLoop.State(old).Clips[0].Speech);
        Assert.Single(renderer.Requests);
        Assert.Null(await runs.ClaimAsync(TimeSpan.FromMinutes(1),monitors:SceneVideoLoop.WaitMonitors));
    }
    [Fact]
    public async Task Stuck_narration_revision_returns_to_the_script()
    {
        var run = await SpeechRun();
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.AudioEnabled = true;
        state.Input = state.Input with { NarrationMode = "dedicated" };
        state.NarrationReturnPhase = "review-wait";
        state.ProjectId = "project";
        state.Clips = [new SceneVideoClip {
            ShotId = run.Id + "-1", Prompt = "A fox kneels in a rooftop garden.", DurationSeconds = 15,
            NarrationText = "The garden was waiting.", Status = "completed", VisualAccepted = true,
            VideoUrl = "https://cynelo.test/clip.mp4" }];
        lease.Run.Phase = "review-wait";
        lease.Run.Status = "waiting";
        lease.Run.Failures = 3;
        lease.Run.Question = new(Guid.NewGuid().ToString("N"), "retry",
            "The current step could not be completed safely (Attempt 3/3.) Your saved work is preserved. Retry this step when ready.",
            [new("retry", "Retry this step"), new("cancel", "Stop here")]);
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "waiting", "Stuck after revise");
        await runs.ReplyAsync(run.Id, (await runs.GetAsync(run.Id))!.Revision, new(lease.Run.Question.Id, "retry", null));
        run = await ActorTick(run.Id);
        Assert.Equal(0, run.Failures);
        run = await ActorTick(run.Id);
        Assert.Equal(0, run.Failures);
        Assert.Equal("narration-plan", run.Phase);
        run = await ActorTick(run.Id);
        Assert.Equal(0, run.Failures);
        Assert.Equal("waiting", run.Status);
        Assert.Equal("narration-review", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, choice => choice.Id == "revise");
        Assert.DoesNotContain("could not be completed safely", run.Summary + run.Question.Prompt);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", "{\"softness\":0.5,\"accent\":null,\"paceOverride\":null}"));
        run = await ActorTick(run.Id);
        Assert.Equal(0, run.Failures);
        Assert.Equal("waiting", run.Status);
        Assert.Equal("narration-background", run.Question!.Kind);
    }
    [Fact]
    public async Task Traced_http_narration_approval_advances_without_retry_loop()
    {
        var run = await SpeechRun();
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.AudioEnabled = true;
        state.Input = state.Input with { NarrationMode = "dedicated" };
        state.NarrationReturnPhase = "review-wait";
        state.ProjectId = "project";
        state.Clips = [new SceneVideoClip {
            ShotId = run.Id + "-1", Prompt = "A fox kneels in a rooftop garden.", DurationSeconds = 15,
            NarrationText = "Are you waiting for the moon, too?", Status = "completed", VisualAccepted = true,
            Speech = production.Speech, VideoUrl = "https://cynelo.test/clip.mp4" }];
        lease.Run.Phase = "review-wait";
        lease.Run.Status = "waiting";
        lease.Run.Failures = 3;
        lease.Run.Question = new(Guid.NewGuid().ToString("N"), "retry",
            "The current step could not be completed safely (Attempt 3/3.) Your saved work is preserved. Retry this step when ready.",
            [new("retry", "Retry this step"), new("cancel", "Stop here")]);
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "waiting", "Stuck after revise");

        var httpProduction = new HttpSceneVideoProduction(
            new TracedClientFactory(req => new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    req.RequestUri!.AbsolutePath.EndsWith("/narration-models") ? "[\"kokoro\",\"eleven_multilingual_v2\"]" : "true",
                    System.Text.Encoding.UTF8, "application/json")
            }),
            new TracedOptionsMonitor("http://cynelo.test/api/agctor/render"));
        var tracedLoop = new SceneVideoLoop(runs, memory, planner, interpreter, renderer, options,
            NullLogger<SceneVideoLoop>.Instance, production: httpProduction, critic: critic, audio: audio);

        async Task<AgentRun> TracedTick(string id)
        {
            using var runtime = new InMemoryActorRuntime();
            await runtime.InitializeAsync(new Dictionary<string, object>());
            var worker = new SceneVideoWorker(runs, tracedLoop, runtime, options, NullLogger<SceneVideoWorker>.Instance);
            var claimed = await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors);
            Assert.NotNull(claimed);
            await worker.ExecuteLeaseAsync(claimed!, default);
            return (await runs.GetAsync(id))!;
        }

        await runs.ReplyAsync(run.Id, (await runs.GetAsync(run.Id))!.Revision, new(lease.Run.Question.Id, "retry", null));
        run = await TracedTick(run.Id);
        run = await TracedTick(run.Id);
        run = await TracedTick(run.Id);
        Assert.Equal(0, run.Failures);
        Assert.Equal("waiting", run.Status);
        Assert.Equal("narration-review", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == "approve");
        Assert.Contains(run.Question.Choices, c => c.Id == "approve-cloud");

        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", "{\"softness\":0.5,\"accent\":null,\"paceOverride\":null}"));
        run = await TracedTick(run.Id);
        Assert.Equal(0, run.Failures);
        Assert.Equal("waiting", run.Status);
        Assert.Equal("narration-background", run.Question!.Kind);

        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "preserve", null));
        run = await TracedTick(run.Id);
        Assert.Equal(0, run.Failures);
        Assert.Equal("running", run.Status);
        Assert.Equal("clip-audio-plan", run.Phase);
    }
    private sealed class TracedClientFactory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SceneVideoTraceHandler(name == "SceneVideoPlanner" ? "ollama" : "cynelo") { InnerHandler = new StubHandler(respond) });
    }
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }
    private sealed class TracedOptionsMonitor(string baseUrl) : IOptionsMonitor<SceneVideoOptions>
    {
        public SceneVideoOptions CurrentValue { get; } = new() { RendererBaseUrl = baseUrl };
        public SceneVideoOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<SceneVideoOptions, string?> listener) => null;
    }
    [Fact]
    public async Task Narration_revision_keeps_its_phase_when_the_voice_list_fails()
    {
        var run = await SpeechRun();
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.AudioEnabled = true;
        state.Input = state.Input with { NarrationMode = "dedicated", TotalSeconds = 15, ClipSeconds = 15 };
        state.NarrationReturnPhase = "review-wait";
        state.ProjectId = "project";
        state.Clips = [new SceneVideoClip {
            ShotId = run.Id + "-1", Prompt = "A fox kneels in a rooftop garden.", DurationSeconds = 15,
            Status = "completed", VisualAccepted = true, VideoUrl = "https://cynelo.test/clip.mp4" }];
        lease.Run.Phase = "narration-plan";
        lease.Run.Status = "running";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Revise narration");
        production.NarrationModelsError = new InvalidOperationException("Missing studio result.");
        run = await ActorTick(run.Id);
        Assert.Equal("narration-plan", run.Phase);
        Assert.Equal("running", run.Status);
        Assert.Null(run.Question);
    }
    [Fact]
    public async Task Structured_routes_survive_restart_and_are_scoped_to_the_run()
    {
        var run = await ProductionRun();
        for(var i=0;i<15 && run.Status!="waiting";i++) run=await ActorTick(run.Id);
        var reopened = new SqliteAgentRunStore(Path.Combine(dir,"runs.db"));
        var events = await reopened.EventsAsync(run.Id);
        var routed=events.Where(e=>e.Route!=null).ToArray();
        Assert.Contains(routed,e=>e.Route!.From=="Director" && e.Route.To=="Planner");
        Assert.Contains(routed,e=>e.Route!.From=="Planner" && e.Route.To=="Director");
        Assert.Contains(routed,e=>e.Route!.To=="Human");
        Assert.All(routed,e=>Assert.Equal(run.Id,e.RunId));
        Assert.Equal(routed.Select(e=>e.Sequence).Distinct().Count(),routed.Length);
        Assert.Empty(await reopened.EventsAsync("another-run"));
        Assert.Empty(await reopened.EventsAsync(run.Id,events.Last().Sequence));
        await runs.ReplyAsync(run.Id,run.Revision,new(run.Question!.Id,"approve",null));
        var answer=Assert.Single(await reopened.EventsAsync(run.Id,events.Last().Sequence));
        Assert.Equal("Human",answer.Route!.From); Assert.Equal("Director",answer.Route.To);
    }

    [Fact]
    public async Task Hallucinated_speech_does_not_pollute_scene_memory_and_routes_to_voice_actor_vocal_strip()
    {
        audio.Understood = false;
        production.Speech = new("detected", "en", .95, "Fits in a collage, sometimes no need to sin alone", "Speech detected",
            Words: [new("Fits", 1.0, 1.4), new("alone", 3.5, 4.0)]);
        var run = await SpeechRun("none");
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.AudioEnabled = true;
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Audio enabled");

        for (var i = 0; i < 25 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("speech-review", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == "strip-vocals");
        // No-speech clips must NOT offer nonsensical English-speech or enter-a-language options.
        Assert.DoesNotContain(run.Question.Choices, c => c.Id is "english" or "correct");
        Assert.Contains("No speech was requested", run.Question.Prompt);

        // Gibberish must NOT be persisted as confirmed dialogue in Scene Memory.
        var ws = await memory.GetAsync(run.WorkspaceId);
        Assert.DoesNotContain(ws?.Prompts?.SelectMany(p => p.TimedEvents ?? []) ?? [],
            e => e.Status == "confirmed" && (e.Dialogue?.Contains("collage") ?? false));

        // Choosing strip-vocals routes through Voice Actor (speech-repair) then Audio Engineer (clip-audio-plan).
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "strip-vocals", null));
        run = await ActorTick(run.Id);
        Assert.Equal("speech-repair", run.Phase);
        Assert.Equal(SceneVideoRoles.VoiceActor, SceneVideoRoles.Owner(run));
        run = await ActorTick(run.Id);
        Assert.Equal("clip-audio-plan", run.Phase);
        Assert.Equal(SceneVideoRoles.AudioEngineer, SceneVideoRoles.Owner(run));
        var updated = SceneVideoLoop.State(run);
        Assert.True(updated.Clips[0].StripOriginalVocals);
        Assert.Equal("", updated.Clips[0].NarrationText);
        Assert.Equal("repaired-vocal-strip", updated.Clips[0].SpeechDiagnosis);

        var events = await runs.EventsAsync(run.Id);
        Assert.Contains(events, e => e.Agent == SceneVideoRoles.DialogueSupervisor);
        Assert.Contains(events, e => e.Agent == SceneVideoRoles.VoiceActor);
    }

    [Fact]
    public async Task Mismatched_dialogue_routes_to_voice_actor_adr_grounded_in_expected_text()
    {
        planner.Spoken = "The traveller says: \"Stay close to the lantern.\"";
        production.Speech = new("detected", "en", .96, "Fits in a collage sometimes.", "Speech detected");
        var run = await SpeechRun("en");
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.AudioEnabled = true;
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Audio enabled");

        for (var i = 0; i < 25 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("speech-review", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == "adr-repair");
        Assert.Contains("Stay close to the lantern.", run.Question.Prompt);

        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "adr-repair", null));
        run = await ActorTick(run.Id);
        Assert.Equal("speech-repair", run.Phase);
        Assert.Equal(SceneVideoRoles.VoiceActor, SceneVideoRoles.Owner(run));
        run = await ActorTick(run.Id);
        Assert.Equal("waiting", run.Status);
        Assert.Equal("narration-review", run.Question!.Kind);
        var updated = SceneVideoLoop.State(run);
        Assert.Equal("Stay close to the lantern.", updated.Clips[0].NarrationText);
        Assert.Equal("repaired-adr", updated.Clips[0].SpeechDiagnosis);
    }

    private async Task<AgentRun> NativeAudioSpeechRun(string expected = "none", int seconds = 15, int? replaceClipIndex = null)
    {
        var run = await Create(review: false, seconds: seconds);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.ProductionEnabled = true;
        state.AudioEnabled = true;
        state.SpeechReviewEnabled = true;
        state.ExpectedSpeechLanguage = expected;
        state.StoryId = "story";
        state.StoryName = "Traveller";
        state.Input = state.Input with { StoryMode = "continue", NarrationMode = "native", ReplaceClipIndex = replaceClipIndex };
        lease.Run.Phase = "project";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Native speech + audio enabled");
        return (await runs.GetAsync(run.Id))!;
    }

    [Fact]
    public async Task Vocal_strip_clip_audio_approval_advances_to_final_audio_and_finishes_without_retry_loop()
    {
        audio.Understood = false;
        production.Speech = new("detected", "es", .92, "a que nukmeado los panerios", "Speech detected",
            Words: [new("a", 0.0, 0.2), new("panerios", 1.2, 2.0)]);
        var run = await NativeAudioSpeechRun(expected: "none", seconds: 15, replaceClipIndex: 3);

        for (var i = 0; i < 25 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("speech-review", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == "strip-vocals");

        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "strip-vocals", null));
        run = (await runs.GetAsync(run.Id))!;
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("clip-audio-decision", run.Phase);
        Assert.Equal("clip-audio-review", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == "approve");

        // Approving the vocal-stripped clip must advance cleanly without hitting the retry loop.
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
            Assert.DoesNotContain("could not be completed safely", run.Summary);
        }
        Assert.Equal("audio-decision", run.Phase);
        Assert.Equal("audio-review", run.Question!.Kind);
        var afterClipApprove = SceneVideoLoop.State(run);
        Assert.True(afterClipApprove.Clips[0].Accepted);
        Assert.Equal("strip-vocals", afterClipApprove.Clips[0].AudioDecision);
        Assert.Equal("version-1", afterClipApprove.Clips[0].ApprovedAudioVersion);
        Assert.NotNull(production.AudioPlan?.Narration);
        Assert.Equal([""], production.AudioPlan!.Narration!.Scripts);
        Assert.Contains(production.AudioPlan.Approved!, a => a.ClipNumber == 1 && a.Version == "version-1");

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "improved", null));
        for (var i = 0; i < 10 && !run.IsTerminal; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("completed", run.Status);
        Assert.Equal("improved", production.AudioChoice);
    }

    [Fact]
    public async Task Stuck_vocal_strip_clip_audio_decision_recovers_after_retry_without_looping()
    {
        var run = await NativeAudioSpeechRun(expected: "none", seconds: 15, replaceClipIndex: 3);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.ProjectId = "project";
        state.Clips = [new SceneVideoClip {
            ShotId = run.Id + "-1", Prompt = "Zoom smoothly into the moon.", DurationSeconds = 5,
            Status = "completed", VideoUrl = "https://cynelo.test/clip3.mp4",
            VisualAccepted = true, SpeechAccepted = true,
            AudioReviewRequired = true, StripOriginalVocals = true,
            AudioDecision = "strip-vocals", SpeechDiagnosis = "repaired-vocal-strip",
            SpeechVerified = false, KeepOriginalAudio = false, NarrationText = "",
            ApprovedAudioVersion = "version-1",
            AudioPreview = new(true, "Clip audio prepared", JsonSerializer.SerializeToElement(new { }), "version-1"),
            AudioPreviewReview = new("uncertain", "Compare the versions", [])
        }];
        lease.Run.Phase = "clip-audio-decision";
        lease.Run.Status = "waiting";
        lease.Run.Failures = 3;
        lease.Run.Question = new(Guid.NewGuid().ToString("N"), "retry",
            "The current step could not be completed safely (Attempt 3/3.) Your saved work is preserved. Retry this step when ready.",
            [new("retry", "Retry this step"), new("cancel", "Stop here")]);
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "waiting", lease.Run.Question.Prompt);

        run = await runs.ReplyAsync(run.Id, (await runs.GetAsync(run.Id))!.Revision, new(lease.Run.Question.Id, "retry", null));
        run = await ActorTick(run.Id);
        Assert.Equal(0, run.Failures);
        run = await ActorTick(run.Id);
        Assert.Equal(0, run.Failures);
        Assert.Equal("waiting", run.Status);
        Assert.Equal("clip-audio-review", run.Question!.Kind);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
            Assert.DoesNotContain("could not be completed safely", run.Summary);
        }
        Assert.Equal("audio-decision", run.Phase);
        Assert.Equal("audio-review", run.Question!.Kind);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "improved", null));
        for (var i = 0; i < 10 && !run.IsTerminal; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("completed", run.Status);
    }

    [Fact]
    public async Task Multi_clip_vocal_strip_on_first_clip_advances_to_second_clip_and_finishes()
    {
        audio.Understood = false;
        production.Speech = new("detected", "en", .95, "Unintended hallucinated words", "Speech detected",
            Words: [new("Unintended", 0.5, 1.1)]);
        var run = await NativeAudioSpeechRun(expected: "none", seconds: 30);

        for (var i = 0; i < 25 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("speech-review", run.Question!.Kind);
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "strip-vocals", null));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("clip-audio-review", run.Question!.Kind);

        // Clip 2 has clean silence (no speech).
        production.Speech = new("no-speech", null, 0, "", "No speech detected.");
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
        run = await ActorTick(run.Id);
        Assert.Equal(0, run.Failures);
        Assert.Equal("prepare", run.Phase);
        Assert.Equal(1, SceneVideoLoop.State(run).Current);
        Assert.True(SceneVideoLoop.State(run).Clips[0].Accepted);
        Assert.Equal("strip-vocals", SceneVideoLoop.State(run).Clips[0].AudioDecision);

        // Clip 2 renders, passes speech check (no-speech), then awaits clip-audio-review.
        for (var i = 0; i < 25 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("clip-audio-decision", run.Phase);
        Assert.Equal("clip-audio-review", run.Question!.Kind);
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));

        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("audio-decision", run.Phase);
        Assert.Equal("audio-review", run.Question!.Kind);
        var finalState = SceneVideoLoop.State(run);
        Assert.All(finalState.Clips, c => Assert.True(c.Accepted));
        Assert.Equal("strip-vocals", finalState.Clips[0].AudioDecision);
        Assert.Equal("keep-original", finalState.Clips[1].AudioDecision);
        Assert.Equal(2, production.AudioPlan!.Approved!.Count);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "improved", null));
        for (var i = 0; i < 10 && !run.IsTerminal; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("completed", run.Status);
    }

    [Fact]
    public async Task Mismatched_dialogue_adr_repair_completes_through_clip_audio_approval_and_finish()
    {
        planner.Spoken = "The traveller says: \"Stay close to the lantern.\"";
        production.Speech = new("detected", "en", .96, "Fits in a collage sometimes.", "Speech detected");
        var run = await NativeAudioSpeechRun(expected: "en", seconds: 15);

        for (var i = 0; i < 25 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("speech-review", run.Question!.Kind);
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "adr-repair", null));
        for (var i = 0; i < 10 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("narration-review", run.Question!.Kind);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
        run = await ActorTick(run.Id);
        Assert.Equal(0, run.Failures);
        Assert.Equal("narration-background", run.Question!.Kind);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "preserve", null));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("clip-audio-decision", run.Phase);
        Assert.Equal("clip-audio-review", run.Question!.Kind);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("audio-decision", run.Phase);
        Assert.Equal("replace-with-narration", SceneVideoLoop.State(run).Clips[0].AudioDecision);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "improved", null));
        for (var i = 0; i < 10 && !run.IsTerminal; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("completed", run.Status);
    }

    [Fact]
    public async Task Vocal_strip_clip_audio_retry_only_then_approve_completes_without_error()
    {
        audio.Understood = false;
        production.Speech = new("detected", "en", .94, "Hallucinated words", "Speech detected");
        var run = await NativeAudioSpeechRun(expected: "none", seconds: 15);

        for (var i = 0; i < 25 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("speech-review", run.Question!.Kind);
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "strip-vocals", null));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("clip-audio-review", run.Question!.Kind);
        Assert.Equal(1, production.PreviewCalls);

        // Retry audio only regenerates the clip preview and returns cleanly to clip-audio-review.
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "retry", null));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("clip-audio-review", run.Question!.Kind);
        Assert.Equal(2, production.PreviewCalls);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("audio-decision", run.Phase);
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "improved", null));
        for (var i = 0; i < 10 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
    }

    [Fact]
    public async Task Vocal_strip_clip_audio_failure_keep_original_recovery_clears_strip_flag_and_finishes()
    {
        audio.Understood = false;
        production.Speech = new("detected", "en", .94, "Hallucinated words", "Speech detected");
        var run = await NativeAudioSpeechRun(expected: "none", seconds: 15);

        for (var i = 0; i < 25 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("speech-review", run.Question!.Kind);
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "strip-vocals", null));

        // Fail clip-audio-process so recovery choices are offered.
        production.ClipAudioError = new HttpRequestException("Separator offline");
        for (var i = 0; i < 20 && run.Status != "waiting"; i++)
        {
            MakeDue(run.Id);
            run = await ActorTick(run.Id);
        }
        Assert.Equal("clip-audio-process", run.Phase);
        Assert.Equal("retry", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == "keep-original");

        production.ClipAudioError = null;
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "keep-original", null));
        for (var i = 0; i < 10 && !run.IsTerminal; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("completed", run.Status);
        var finalState = SceneVideoLoop.State(run);
        Assert.True(finalState.Clips[0].KeepOriginalAudio);
        Assert.False(finalState.Clips[0].StripOriginalVocals);
        Assert.Equal("keep-original", finalState.Clips[0].AudioDecision);
        Assert.Equal("original", production.AudioChoice);
    }

    [Fact]
    public async Task Regenerating_clip_after_vocal_strip_failure_clears_strip_flag_and_diagnosis()
    {
        audio.Understood = false;
        production.Speech = new("detected", "en", .94, "Hallucinated words", "Speech detected");
        var run = await NativeAudioSpeechRun(expected: "none", seconds: 15);

        for (var i = 0; i < 25 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("speech-review", run.Question!.Kind);
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "strip-vocals", null));

        production.ClipAudioError = new HttpRequestException("Separator offline");
        for (var i = 0; i < 20 && run.Status != "waiting"; i++)
        {
            MakeDue(run.Id);
            run = await ActorTick(run.Id);
        }
        Assert.Equal("clip-audio-process", run.Phase);
        Assert.Contains(run.Question!.Choices, c => c.Id == "regenerate");

        production.ClipAudioError = null;
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "regenerate", null));
        run = await ActorTick(run.Id);
        Assert.Equal(0, run.Failures);
        Assert.Equal("submit", run.Phase);
        var regenerated = SceneVideoLoop.State(run).Clips[0];
        Assert.Equal(2, regenerated.RenderAttempt);
        Assert.False(regenerated.StripOriginalVocals);
        Assert.Null(regenerated.SpeechDiagnosis);
        Assert.Null(regenerated.AudioDecision);
        Assert.False(regenerated.KeepOriginalAudio);
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("skip-timing")]
    public async Task Native_speech_review_accept_and_skip_timing_advance_through_clip_audio_review_and_finish(string speechChoice)
    {
        audio.Understood = true;
        production.Speech = new("detected", "en", .70, "Hello my friend", "Low confidence speech",
            TimingStatus: speechChoice == "skip-timing" ? "untimed" : "measured");
        planner.Spoken = "The traveller says: \"Hello my friend.\"";
        var run = await NativeAudioSpeechRun(expected: "en", seconds: 15);

        for (var i = 0; i < 25 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("speech-review", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == speechChoice);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, speechChoice, null));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("clip-audio-decision", run.Phase);
        Assert.Equal("clip-audio-review", run.Question!.Kind);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("audio-decision", run.Phase);
        Assert.Equal("keep-original", SceneVideoLoop.State(run).Clips[0].AudioDecision);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question!.Id, "improved", null));
        for (var i = 0; i < 10 && !run.IsTerminal; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("completed", run.Status);
    }

    [Fact]
    public async Task AdvanceClip_still_rejects_unrecognized_audio_decision_when_review_is_required()
    {
        var run = await NativeAudioSpeechRun(expected: "none", seconds: 15);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.MaxAttempts = 1;
        state.ProjectId = "project";
        state.Clips = [new SceneVideoClip {
            ShotId = run.Id + "-1", Prompt = "Moon zoom.", DurationSeconds = 5,
            Status = "completed", VideoUrl = "https://cynelo.test/clip.mp4",
            VisualAccepted = true, SpeechAccepted = true,
            Speech = production.Speech,
            AudioReviewRequired = true, KeepOriginalAudio = false,
            AudioDecision = "unexpected-decision",
            ApprovedAudioVersion = "version-1",
            AudioPreview = new(true, "Prepared", JsonSerializer.SerializeToElement(new { }), "version-1")
        }];
        lease.Run.Phase = "review-wait";
        lease.Run.Status = "running";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "running", "Unrecognized audio decision");

        // ReviewChecks does not recognize "unexpected-decision", so it asks speech-review rather than advancing.
        run = await ActorTick(run.Id);
        Assert.Equal("waiting", run.Status);
        Assert.Equal("speech-review", run.Question!.Kind);
        Assert.False(SceneVideoLoop.State(run).Clips[0].Accepted);
    }

    [Theory]
    [InlineData("improved")]
    [InlineData(null)]
    public async Task Audio_review_natural_language_no_audio_scopes_to_current_clip_and_preserves_earlier_clips(string? selectedChoice)
    {
        audio.InstructionInterpreter = (text, kind) =>
            text.Contains("don't need any audio", StringComparison.OrdinalIgnoreCase)
                ? new("remove-all-audio", "current-clip", "Remove speech and background audio tracks for this clip.")
                : new("none", "current-clip", "No audio edit.");

        var run = await NativeAudioSpeechRun(expected: "none", seconds: 15, replaceClipIndex: 3);
        production.Speech = new("no-speech", null, 0, "", "No speech detected.");
        run = await ReachFinalAudioReview(run);
        Assert.Equal("audio-decision", run.Phase);
        Assert.Equal("audio-review", run.Question!.Kind);

        // User types "we don't need any audio for now" while working on Clip 3 (with or without selecting a radio option).
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, selectedChoice, "we don't need any audio for now"));
        run = await ActorTick(run.Id);
        Assert.Equal(0, run.Failures);
        Assert.Equal("audio-edit", run.Phase);
        Assert.Equal(SceneVideoRoles.AudioEngineer, SceneVideoRoles.Owner(run));

        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("audio-decision", run.Phase);
        Assert.Equal("audio-review", run.Question!.Kind);
        Assert.Contains("while preserving earlier clips", run.Question.Prompt);
        Assert.Empty(production.Deliveries);

        // Verify the Audio Engineer ONLY removed Clip 3's tracks — never cleared Clips 1 & 2 globally!
        var removal = Assert.Single(production.TimelineSyncs, s => s.RemoveTrackKinds is { Count: > 0 });
        Assert.False(removal.ClearAllClips);
        Assert.Equal(3, removal.ClipSlot);
        Assert.Contains("audio", removal.RemoveTrackKinds!);
        Assert.Contains("speech", removal.RemoveTrackKinds!);

        // Verify the regenerated audio plan silences ONLY Clip 3 while preserving continuousMusic for earlier clips.
        Assert.NotNull(production.AudioPlan);
        Assert.False(production.AudioPlan!.SilenceAll);
        Assert.True(production.AudioPlan.ContinuousMusic);
        Assert.Equal(["silent"], production.AudioPlan.ClipAudioModes);

        var updated = SceneVideoLoop.State(run);
        Assert.False(updated.SilenceAllAudio);
        Assert.True(updated.Clips[0].MuteAllAudio);
        Assert.Equal("silent", updated.Clips[0].AudioDecision);

        // Now user approves the updated audio and finishes cleanly.
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "improved", null));
        for (var i = 0; i < 10 && !run.IsTerminal; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("completed", run.Status);
        Assert.Equal("improved", production.AudioChoice);
        Assert.Single(production.Deliveries);
    }

    [Fact]
    public async Task Audio_review_explicit_all_clips_request_silences_entire_film()
    {
        audio.InstructionInterpreter = (_, _) =>
            new("remove-all-audio", "all-clips", "Remove all speech and background audio tracks across the entire film.");

        var run = await NativeAudioSpeechRun(expected: "none", seconds: 15, replaceClipIndex: 3);
        production.Speech = new("no-speech", null, 0, "", "No speech detected.");
        run = await ReachFinalAudioReview(run);
        Assert.Equal("audio-review", run.Question!.Kind);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, null, "remove audio from the entire film"));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("audio-decision", run.Phase);
        Assert.Contains("All audio tracks were removed", run.Question!.Prompt);
        var removal = Assert.Single(production.TimelineSyncs, s => s.RemoveTrackKinds is { Count: > 0 });
        Assert.True(removal.ClearAllClips);
        Assert.True(production.AudioPlan!.SilenceAll);
        Assert.Equal("none", production.AudioPlan.BackgroundMusic);
        Assert.False(production.AudioPlan.ContinuousMusic);
    }

    [Fact]
    public async Task Clip_audio_review_natural_language_no_audio_silences_current_clip_and_advances_cleanly()
    {
        audio.InstructionInterpreter = (text, kind) =>
            new("remove-all-audio", "current-clip", "Remove speech and background tracks for this clip.");

        var run = await NativeAudioSpeechRun(expected: "none", seconds: 15, replaceClipIndex: 3);
        production.Speech = new("no-speech", null, 0, "", "No speech detected.");
        for (var i = 0; i < 25 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("clip-audio-decision", run.Phase);
        Assert.Equal("clip-audio-review", run.Question!.Kind);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, null, "we don't need any audio for this clip"));
        run = await ActorTick(run.Id);
        Assert.Equal("audio-edit", run.Phase);
        Assert.Equal(SceneVideoRoles.AudioEngineer, SceneVideoRoles.Owner(run));

        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("clip-audio-decision", run.Phase);
        Assert.Equal("clip-audio-review", run.Question!.Kind);
        var removal = Assert.Single(production.TimelineSyncs, s => s.RemoveTrackKinds is { Count: > 0 });
        Assert.False(removal.ClearAllClips);
        Assert.Equal(3, removal.ClipSlot);
        Assert.Contains("audio", removal.RemoveTrackKinds!);
        Assert.Contains("speech", removal.RemoveTrackKinds!);
        Assert.Equal(["silent"], production.AudioPlan!.ClipAudioModes);

        // Approving the silent clip preview advances cleanly with AudioDecision == "silent".
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("audio-decision", run.Phase);
        Assert.Equal("silent", SceneVideoLoop.State(run).Clips[0].AudioDecision);
        Assert.True(SceneVideoLoop.State(run).Clips[0].Accepted);
    }

    [Theory]
    [InlineData("remove-speech", "speech", "strip-vocals")]
    [InlineData("remove-background", "audio", "remove-background")]
    public async Task Audio_review_remove_speech_and_remove_background_invoke_matching_timeline_tools(
        string action, string expectedRemovedKind, string expectedClipMode)
    {
        audio.InstructionInterpreter = (_, _) => new(action, "all-clips", $"Apply {action}.");
        var run = await NativeAudioSpeechRun(expected: "en", seconds: 15);
        planner.Spoken = "The traveller says: \"Hello my friend.\"";
        production.Speech = new("detected", "en", .98, "Hello my friend", "English speech");
        run = await ReachFinalAudioReview(run);
        Assert.Equal("audio-review", run.Question!.Kind);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, null, $"Please {action}"));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("audio-decision", run.Phase);
        Assert.Equal("audio-review", run.Question!.Kind);

        var removal = Assert.Single(production.TimelineSyncs, s => s.RemoveTrackKinds is { Count: > 0 });
        Assert.Equal([expectedRemovedKind], removal.RemoveTrackKinds!);
        Assert.Equal([expectedClipMode], production.AudioPlan!.ClipAudioModes);
        if (action == "remove-background")
        {
            Assert.Equal("none", production.AudioPlan.BackgroundMusic);
            Assert.False(production.AudioPlan.ContinuousMusic);
        }
        else
        {
            Assert.True(SceneVideoLoop.State(run).Clips[0].StripOriginalVocals);
            Assert.Equal("strip-vocals", SceneVideoLoop.State(run).Clips[0].AudioDecision);
        }
    }

    [Fact]
    public async Task Speech_review_natural_language_no_audio_removes_all_tracks_and_advances()
    {
        audio.Understood = false;
        audio.InstructionInterpreter = (_, _) => new("remove-all-audio", "current-clip", "Remove all audio tracks for this clip.");
        production.Speech = new("detected", "es", .91, "garbled words", "Speech detected");
        var run = await NativeAudioSpeechRun(expected: "none", seconds: 15);

        for (var i = 0; i < 25 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("speech-review", run.Question!.Kind);

        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, null, "we don't need any audio for now"));
        for (var i = 0; i < 15 && run.Status != "waiting"; i++)
        {
            run = await ActorTick(run.Id);
            Assert.Equal(0, run.Failures);
        }
        Assert.Equal("clip-audio-decision", run.Phase);
        Assert.Equal("clip-audio-review", run.Question!.Kind);
        Assert.True(SceneVideoLoop.State(run).Clips[0].MuteAllAudio);
        var removal = Assert.Single(production.TimelineSyncs, s => s.RemoveTrackKinds is { Count: > 0 });
        Assert.Contains("audio", removal.RemoveTrackKinds!);
        Assert.Contains("speech", removal.RemoveTrackKinds!);
    }

    [Fact]
    public async Task Ollama_audio_engineer_interpret_instruction_parses_structured_actions_and_falls_back_safely()
    {
        var validClient = new TracedClientFactory(_ => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    message = new
                    {
                        content = JsonSerializer.Serialize(new
                        {
                            action = "remove-all-audio",
                            scope = "all-clips",
                            summary = "Remove all speech and background audio tracks."
                        })
                    }
                }),
                System.Text.Encoding.UTF8, "application/json")
        });
        var engineer = new OllamaSceneAudioEngineer(validClient);
        // Even if the model returns "all-clips" for "we don't need any audio for now", scope stays clamped to "current-clip".
        var plan = await engineer.InterpretInstructionAsync("we don't need any audio for now", "audio-review", "Moon zoom", 1, 1, "gemma4:latest", default);
        Assert.Equal("remove-all-audio", plan.Action);
        Assert.Equal("current-clip", plan.Scope);
        Assert.Contains("Remove all", plan.Summary);

        // Explicit global phrasing ("entire film") allows "all-clips".
        var globalPlan = await engineer.InterpretInstructionAsync("remove audio from the entire film", "audio-review", "Moon zoom", 1, 1, "gemma4:latest", default);
        Assert.Equal("remove-all-audio", globalPlan.Action);
        Assert.Equal("all-clips", globalPlan.Scope);

        // Unknown action or broken transport safely falls back to "none" without throwing.
        var badClient = new TracedClientFactory(_ => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    message = new { content = "{\"action\":\"delete-video\",\"scope\":\"bogus\",\"summary\":\"\"}" }
                }),
                System.Text.Encoding.UTF8, "application/json")
        });
        var fallback = await new OllamaSceneAudioEngineer(badClient)
            .InterpretInstructionAsync("something invalid", "clip-audio-review", "Moon zoom", 1, 1, "gemma4:latest", default);
        Assert.Equal("none", fallback.Action);
        Assert.Equal("current-clip", fallback.Scope);

        var offlineClient = new TracedClientFactory(_ => throw new HttpRequestException("Ollama offline"));
        var offline = await new OllamaSceneAudioEngineer(offlineClient)
            .InterpretInstructionAsync("we don't need any audio", "audio-review", "Moon zoom", 1, 1, "gemma4:latest", default);
        Assert.Equal("none", offline.Action);
        Assert.Equal("current-clip", offline.Scope);
    }

    [Fact]
    public async Task Clip_audio_review_when_improved_unavailable_offers_keep_original_hides_music_and_cancel_and_completes()
    {
        var run = await SpeechRun();
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.AudioEnabled = true;
        state.Input = state.Input with { NarrationMode = "dedicated", TotalSeconds = 15 };
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Dedicated ready");

        for (var i = 0; i < 15 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("review", run.Question!.Kind);
        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "approve", null));

        production.PreviewAvailable = false;
        for (var i = 0; i < 30; i++)
        {
            run = await ActorTick(run.Id);
            if (run.Status != "waiting") continue;
            if (run.Question!.Kind == "continuity")
            {
                await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "accept", null));
                continue;
            }
            break;
        }

        Assert.Equal("clip-audio-review", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == "retry");
        Assert.Contains(run.Question.Choices, c => c.Id == "keep-original");
        Assert.Contains(run.Question.Choices, c => c.Id == "narration");
        Assert.DoesNotContain(run.Question.Choices, c => c.Id == "approve");
        Assert.DoesNotContain(run.Question.Choices, c => c.Id == "balance");
        Assert.DoesNotContain(run.Question.Choices, c => c.Id == "music");
        Assert.DoesNotContain(run.Question.Choices, c => c.Id == "cancel");

        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "keep-original", null));
        for (var i = 0; i < 20 && !run.IsTerminal; i++)
        {
            run = await ActorTick(run.Id);
            if (run.Status == "waiting" && run.Question!.Kind == "clip-audio-review")
                await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "keep-original", null));
        }
        Assert.Equal("completed", run.Status);
        var doneState = SceneVideoLoop.State(run);
        Assert.All(doneState.Clips, c =>
        {
            Assert.True(c.KeepOriginalAudio);
            Assert.Equal("keep-original", c.AudioDecision);
        });
        Assert.Equal("original", production.AudioChoice);
    }

    [Fact]
    public async Task Typed_keep_original_instruction_during_clip_audio_review_keeps_original_and_advances()
    {
        audio.InstructionInterpreter = (_, _) => new SceneAudioInstructionPlan(
            "keep-original",
            "current-clip",
            "Keep the clip's original audio.");
        production.PreviewAvailable = false;
        var run = await NativeAudioSpeechRun(expected: "en", seconds: 15);
        for (var i = 0; i < 25 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("clip-audio-review", run.Question!.Kind);

        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, null, "Just keep original audio"));
        for (var i = 0; i < 15 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.True(SceneVideoLoop.State(run).Clips[0].KeepOriginalAudio);
        Assert.Equal("keep-original", SceneVideoLoop.State(run).Clips[0].AudioDecision);
        Assert.Equal("original", production.AudioChoice);
    }

    private sealed class Audio : ISceneAudioEngineer {
        public string ReviewStatus = "uncertain";
        public string? LastReviewPrompt;
        public Task<IReadOnlyList<string>> NarrationAsync(string prompt,string model,IReadOnlyList<SceneVideoClip> clips,CancellationToken ct)=>Task.FromResult<IReadOnlyList<string>>(clips.Select(_=>"A journey begins.").ToArray());
        public string Language="unknown";
        public Task<string> SpeechLanguageAsync(string prompt,string model,CancellationToken ct)=>Task.FromResult(Language);
        public bool Understood=true;
        public Task<bool> SpeechUnderstoodAsync(string prompt,string model,SceneSpeechReport speech,CancellationToken ct)=>Task.FromResult(Understood);
        public Task<SceneAudioPlan> PlanAsync(string prompt, string model, CancellationToken ct) => Task.FromResult(new SceneAudioPlan(true, "Continuous music"));
        public Task<SceneContinuityReport> ReviewAsync(string prompt, string model, SceneAudioDraft draft, CancellationToken ct) {
            LastReviewPrompt = prompt;
            return Task.FromResult(new SceneContinuityReport(ReviewStatus, "Compare the versions", []));
        }
        public Func<string, string, SceneAudioInstructionPlan>? InstructionInterpreter;
        public Task<SceneAudioInstructionPlan> InterpretInstructionAsync(string instruction, string questionKind, string storyPrompt, int clipNumber, int clipCount, string model, CancellationToken ct) =>
            Task.FromResult(InstructionInterpreter?.Invoke(instruction, questionKind) ?? new SceneAudioInstructionPlan("none", questionKind == "audio-review" ? "all-clips" : "current-clip", "No audio track edit requested."));
    }
    private sealed class Production : ISceneVideoProduction
    {
        public Func<SceneAnatomyRequest, SceneAnatomyImage[]>? Anatomy;
        public Task<SceneAnatomyImage[]> AnatomyEvidenceAsync(string runId, SceneAnatomyRequest request, CancellationToken ct)
            => Task.FromResult(Anatomy?.Invoke(request) ?? []);
        public List<SceneTimelineSyncRequest> TimelineSyncs = [];
        public Task SyncTimelineAsync(string runId, SceneTimelineSyncRequest request, CancellationToken ct) { TimelineSyncs.Add(request); return Task.CompletedTask; }
        public bool CloudNarration;
        public Exception? NarrationModelsError;
        public Task<bool> MatchingMusicAvailableAsync(CancellationToken ct) => Task.FromResult(CloudNarration);
        public Task<IReadOnlyList<string>> NarrationModelsAsync(CancellationToken ct) =>
            NarrationModelsError != null ? Task.FromException<IReadOnlyList<string>>(NarrationModelsError)
            : Task.FromResult<IReadOnlyList<string>>(CloudNarration ? ["kokoro", "eleven_multilingual_v2"] : ["kokoro"]);
        public string? RequestedProject; public int? RequestedReplaceClipIndex; public string? RequestedContinuityMedia; public bool? RequestedKeepLaterClips;
        public int SpeechCalls; public SceneAudioPlan? AudioPlan;
        public SceneSpeechReport Speech = new("detected","en",.98,"Hello my friend","English speech");
        public SceneMotionSummary? EndingMotion;
        public bool Shifted;
        public FilmScan? Scan;
        public async Task<SceneVideoEvidence> FilmEvidenceAsync(string key, bool recheck, CancellationToken ct) =>
            (await EvidenceAsync(key, recheck, ct)) with { Scan = Scan };
        public Task<SceneVideoEvidence> EvidenceAsync(string key, bool recheck, CancellationToken ct) { Shifted = recheck; return EvidenceAsync(key, ct); }
        public Task<SceneSpeechReport> InspectSpeechAsync(string key,CancellationToken ct) { SpeechCalls++; return Task.FromResult(Speech); }
        public int PreviewCalls; public bool PreviewAvailable = true;
        public Exception? ProjectError; public Exception? ClipAudioError; public Exception? AudioError;
        public (int? ReplaceClipIndex, string? ContinuityMedia, bool? KeepLaterClips) LastClipAudioReplace;
        public (int? ReplaceClipIndex, string? ContinuityMedia, bool? KeepLaterClips) LastAudioReplace;
        public (int? ReplaceClipIndex, string? ContinuityMedia, bool? KeepLaterClips) LastFinishReplace;
        public Task<SceneAudioDraft> PrepareClipAudioAsync(string run, string project, IReadOnlyList<string> keys, SceneAudioPlan plan, CancellationToken ct,
            int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) {
            PreviewCalls++; AudioPlan = plan;
            LastClipAudioReplace = (replaceClipIndex, continuityMedia, keepLaterClips);
            if (ClipAudioError != null) throw ClipAudioError;
            return Task.FromResult(new SceneAudioDraft(PreviewAvailable, "Clip audio prepared", JsonSerializer.SerializeToElement(new { }), PreviewAvailable ? "version-" + keys.Count : null));
        }
        public bool AudioAvailable = true; public int AudioCalls; public string? AudioChoice;
        public JsonElement? MixEvidence;
        public string? ReviewedHash;
        public bool RejectDelivery;
        public Func<CancellationToken, Task<SceneVideoProject>>? ProjectGate;
        public Task<SceneVideoDelivery> FinishVerifiedAsync(string run, string project, IReadOnlyList<string> keys,
            string reviewedHash, CancellationToken ct, int? replaceClipIndex, string? continuityMedia, bool? keepLaterClips)
        {
            if (RejectDelivery) throw new SceneRenderInterventionException("Review again", "audio_changed");
            ReviewedHash = reviewedHash;
            return FinishAudioAsync(run, project, keys, "improved", ct, replaceClipIndex, continuityMedia, keepLaterClips);
        }
        public Task<SceneAudioDraft> PrepareAudioAsync(string run, string project, IReadOnlyList<string> keys, SceneAudioPlan plan, CancellationToken ct,
            int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) {
            AudioCalls++; AudioPlan=plan;
            LastAudioReplace = (replaceClipIndex, continuityMedia, keepLaterClips);
            if (AudioError != null) throw AudioError;
            return Task.FromResult(new SceneAudioDraft(AudioAvailable, "Compared audio", MixEvidence ?? JsonSerializer.SerializeToElement(new { }), MixHash: new string('a', 64)));
        }
        public Task<SceneVideoDelivery> FinishAudioAsync(string run, string project, IReadOnlyList<string> keys, string choice, CancellationToken ct,
            int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) {
            AudioChoice=choice; return FinishAsync(run, project, keys, ct, replaceClipIndex, continuityMedia, keepLaterClips);
        }
        public List<IReadOnlyList<string>> Deliveries = [];
        public int? FilmClipCount;
        public Dictionary<int, SceneAnchorEvidence> Anchors = new();
        public List<int> RequestedAnchorSlots = [];
        public SceneRetake? Retake;
        public int RecoveryCalls;
        public Task<SceneVideoProject> RecoverRetakeAsync(string runId, string storyId, string name, string projectId,
            int slot, int seconds, int filmClipCount, CancellationToken ct)
        {
            RecoveryCalls++;
            Assert.Equal(2, slot);
            Assert.Equal(10, seconds);
            Assert.Equal(3, filmClipCount);
            return Task.FromResult(new SceneVideoProject(projectId, FilmClipCount: filmClipCount, Retake: Retake));
        }
        public Task<SceneVideoProject> EnsureRetakeAsync(string runId, string storyId, string name, string projectId,
            int slot, string retakeId, CancellationToken ct) =>
            Task.FromResult(new SceneVideoProject(projectId, FilmClipCount: 3, Retake: Retake));
        public Task<SceneVideoProject> EnsureProjectAsync(string run, string story, string mode, string name, CancellationToken ct,
            string? projectId = null, int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) {
            RequestedProject = projectId; RequestedReplaceClipIndex = replaceClipIndex; RequestedContinuityMedia = continuityMedia;
            RequestedKeepLaterClips = keepLaterClips;
            if (ProjectGate != null) return ProjectGate(ct);
            if (ProjectError != null) throw ProjectError;
            return Task.FromResult(new SceneVideoProject(projectId ?? "project", FilmClipCount: FilmClipCount));
        }
        public Task<SceneAnchorEvidence?> AnchorEvidenceAsync(string runId, string projectId, int filmSlot, string? continuityMedia, CancellationToken ct)
        {
            RequestedAnchorSlots.Add(filmSlot);
            return Task.FromResult(Anchors.TryGetValue(filmSlot, out var ev) ? ev : null);
        }
        public Task<bool> SelectTakeAsync(string key, string selected, CancellationToken ct) => Task.FromResult(true);
        public Task<SceneVideoEvidence> EvidenceAsync(string key, CancellationToken ct) => Task.FromResult(new SceneVideoEvidence(["start", "middle", "end"], Opening: new(["o1", "o2", "o3"], [0, .5, 1]), Ending: new(["e1", "e2", "e3"], [13.5, 14.25, 14.95]), EndingMotion: EndingMotion));
        public Task<SceneVideoDelivery> FinishAsync(string run, string project, IReadOnlyList<string> keys, CancellationToken ct,
            int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) {
            LastFinishReplace = (replaceClipIndex, continuityMedia, keepLaterClips);
            Deliveries.Add(keys); return Task.FromResult(new SceneVideoDelivery("https://cynelo.test/finished.mp4"));
        }
    }
    private sealed class Critic : ISceneVideoCritic
    {
        public SceneAnatomyFinding[] Anatomy = [];
        public Task<SceneAnatomyFinding[]> InspectAnatomyAsync(SceneAnatomySubject[] cast, SceneAnatomyImage[] images,
            CancellationToken ct) => Task.FromResult(Anatomy);
        public RetakeFraming? Framing;
        public Task<RetakeFraming?> CheckRetakeFramingAsync(string instruction, SceneBoundaryFrames opening, CancellationToken ct) =>
            Task.FromResult(Framing);
        public string Status = "passed"; public string EndingStatus = "observed"; public int Calls; public bool Throw; public string? LastPrompt;
        public int EndingCalls;
        public bool TimedOut;
        public bool EndingTimedOut;
        public Task<SceneContinuityReport> InspectEndingAsync(string prompt, SceneVideoEvidence evidence, CancellationToken ct)
        {
            EndingCalls++;
            LastPrompt = prompt;
            return Task.FromResult(EndingTimedOut
                ? new SceneContinuityReport("uncertain", "Ending inspection timed out.", [])
                : new SceneContinuityReport(EndingStatus == "observed" ? "passed" : "uncertain", "Ending only", [],
                    new(EndingStatus, "Inside greenhouse", "Moving toward bench", "Pot", "Entered greenhouse", "Following")));
        }
        public string? SummaryOverride;
        public string[]? ConcernsOverride;
        public FilmFinding? CreatorCheck;
        public Dictionary<string, FilmFinding>? Findings;
        public int OpeningCalls;
        public SceneBoundaryState? ObservedOpening;
        public Task<SceneContinuityReport> CheckAsync(string prompt, SceneVideoEvidence current, SceneVideoEvidence? previous, CancellationToken ct) {
            Calls++; LastPrompt = prompt; if(Throw) throw new HttpRequestException("Offline");
            if (TimedOut) return Task.FromResult(new SceneContinuityReport("uncertain", "Visual review timed out.", []));
            var summary = SummaryOverride ?? "Sampled-frame review";
            var concerns = Status == "passed" ? [] : (ConcernsOverride ?? ["Check the outfit"]);
            return Task.FromResult(new SceneContinuityReport(Status, summary, concerns, new(EndingStatus, "Inside greenhouse", "Moving toward bench", "Pot in both arms", "Entered greenhouse", "Camera follows from behind"), previous == null ? "not_applicable" : Status, "fake-vision", Findings, CreatorCheck));
        }
        public Task<SceneBoundaryState?> InspectOpeningAsync(string? prompt, SceneBoundaryFrames opening, SceneCameraMotionEvidence? openingCamera, CancellationToken ct)
        {
            OpeningCalls++;
            return Task.FromResult(ObservedOpening);
        }
    }
    private sealed class Planner : ISceneVideoPlanner
    {
        public string? Spoken;
        public string? Clarifications;
        public string[] ContextNames = [];
        public SceneFilmAnchor? LastNextAnchor;
        public SceneBoundaryObservation? LastPriorBoundary;
        public SceneVisualRevisionContext? LastVisualRevision;
        public string? RevisedVisualPrompt;
        public Task<SceneVideoPlan> PlanAsync(SceneWorkspace workspace, SceneVideoState state, IReadOnlyList<int> durations, CancellationToken ct)
        { ContextNames = workspace.Entities.Select(e => e.Name).ToArray(); Clarifications = state.Clarifications; LastNextAnchor = state.NextFilmAnchor; LastPriorBoundary = state.PriorFilmBoundary; return Task.FromResult(new SceneVideoPlan(durations.Select((_, i) => i == 0 && Spoken != null ? Spoken : $"The traveller advances to stage {i + 1}.").ToArray())); }
        public Task<string> ReviseVisualPromptAsync(SceneWorkspace workspace, SceneVideoState state, SceneVideoClip clip, SceneVisualRevisionContext feedback, CancellationToken ct)
        {
            LastVisualRevision = feedback;
            return Task.FromResult(RevisedVisualPrompt ?? (clip.Prompt + " [Visually improved]"));
        }
    }
    private sealed class Interpreter : IScenePromptInterpreter
    {
        public Exception? NextError;
        public int Resets;
        public bool WaitForCancellation;
        public Task<ScenePromptExtraction> InterpretAsync(SceneWorkspace w, string prompt, string model,
            IProgress<ScenePromptProgress>? progress, CancellationToken ct)
        {
            progress?.Report(new("section_complete", 1, 2, 1, "private model text"));
            progress?.Report(new("continuity", 0, 0, 2, "private model text"));
            progress?.Report(new("continuity", 0, 0, 2, "private model text"));
            return InterpretAsync(w, prompt, model, ct);
        }
        public Task ResetAsync(SceneWorkspace w, string p, string m, CancellationToken ct) { Resets++; return Task.CompletedTask; }
        private static async Task<ScenePromptExtraction> WaitAsync(CancellationToken ct) { await Task.Delay(Timeout.Infinite, ct); return new([], [], []); }
        public bool RelationshipInValue;
        public List<int> HistorySizes = [];
        public List<string[]> ContextNames = [];
        public Task<ScenePromptExtraction> InterpretAsync(SceneWorkspace w, string prompt, string model, CancellationToken ct)
        {
            if (WaitForCancellation) return WaitAsync(ct);
            if (NextError is { } error) { NextError = null; throw error; }
            ContextNames.Add(w.Entities.Select(e => e.Name).ToArray());
            HistorySizes.Add(w.Prompts?.Count ?? 0);
            var entity = w.Entities.FirstOrDefault();
            if (RelationshipInValue && entity != null)
                return Task.FromResult(new ScenePromptExtraction([new("can", "Watering can", "Object")],
                    [new("can", "held_by", entity.Id, "", false, prompt),
                     new("can", "note", entity.Id, "", false, prompt)], []));
            return Task.FromResult(new ScenePromptExtraction(entity == null ? [new("traveller", "Traveller", "Character")] : [],
                [new(entity?.Id ?? "traveller", "status", "stage " + HistorySizes.Count, "", false, prompt)], []));
        }
    }
    [Theory]
    [InlineData("continue")]
    [InlineData("new")]
    public async Task Story_mode_reaches_renderer_on_first_clip_and_after_restart(string mode)
    {
        var run = await Create(seconds: 30);
        var state = SceneVideoLoop.State(run); state.Input = state.Input with { StoryMode = mode };
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        lease.Run.State = JsonSerializer.SerializeToElement(state); await runs.SaveAsync(lease, "test", "setup", "Ready");
        for (var step = 0; step < 20 && !run.IsTerminal; step++) run = await Tick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Equal(2, renderer.Requests.Count);
        Assert.All(renderer.Requests, request => Assert.Equal(mode, request.StoryMode));
    }
    [Fact]
    public async Task Offline_monitor_replaces_unclear_question_then_recovers_same_job_without_submission()
    {
        var run=await WaitingRun(kind:"retry");
        renderer.Intervention=new("ComfyUI is not responding. Start ComfyUI, then check again.","comfyui_unavailable");
        run=await Tick(run.Id);
        Assert.Equal(renderer.Intervention.Message,run.Question!.Prompt);
        Assert.Equal(new[] { "retry", "restart", "cancel" }, run.Question.Choices.Select(c => c.Id));
        var questionId=run.Question.Id;
        MakeDue(run.Id); run=await Tick(run.Id);
        Assert.Equal(questionId,run.Question!.Id); Assert.Empty(renderer.Requests);
        renderer.Intervention=null;
        MakeDue(run.Id); run=await Tick(run.Id);
        Assert.Equal("running",run.Status); Assert.Null(run.Question);
        Assert.Equal("existing-job",SceneVideoLoop.State(run).Clips[0].ProviderJobId);
        Assert.Empty(renderer.Requests);
    }
    [Fact]
    public async Task Reset_current_clip_preserves_completed_clip_and_retries_one_durable_reset_after_lost_response()
    {
        var run = await WaitingRun(kind: "retry");
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors))!;
        var state = SceneVideoLoop.State(lease.Run); state.Current = 1;
        state.Clips[0].Status = "completed"; state.Clips[0].VideoUrl = "https://cynelo.test/keep.mp4";
        state.Clips[0].LastFrameUrl = "https://cynelo.test/keep.jpg";
        var completed = JsonSerializer.Serialize(state.Clips[0]);
        state.Clips[1].ProviderJobId = "existing-job"; state.Clips[1].Status = "rendering";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "setup", "Current clip interrupted");
        renderer.Intervention = new("Cannot match saved provider job", "recovery_uncertain");
        MakeDue(run.Id); run = await Tick(run.Id);
        Assert.Contains(run.Question!.Choices, c => c.Id == "restart");
        run = await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "restart", null));
        run = await Tick(run.Id); Assert.Equal("reset-render", run.Phase); Assert.Empty(renderer.ResetKeys);
        renderer.LoseResetResponse = true;
        run = await Tick(run.Id); Assert.Equal("reset-render", run.Phase);
        Assert.Equal(1, SceneVideoLoop.State(run).Clips[1].RenderAttempt);
        renderer.LoseResetResponse = false; MakeDue(run.Id); run = await Tick(run.Id);
        state = SceneVideoLoop.State(run);
        Assert.Equal("submit", run.Phase); Assert.Equal(2, state.Clips[1].RenderAttempt);
        Assert.Equal(completed, JsonSerializer.Serialize(state.Clips[0]));
        Assert.Equal(2, renderer.ResetKeys.Count); Assert.Single(renderer.ResetKeys.Distinct());
        Assert.Empty(renderer.Requests);
        Assert.Equal("ready", state.Clips[1].Status);
        Assert.Null(state.Clips[1].ProviderJobId);
    }
    [Fact]
    public async Task Missing_provider_id_reattaches_via_stable_request_key_without_new_render()
    {
        var run = await WaitingRun(kind: "retry");
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1), monitors: SceneVideoLoop.WaitMonitors))!;
        var state = SceneVideoLoop.State(lease.Run); state.Clips[0].ProviderJobId = null;
        lease.Run.State = JsonSerializer.SerializeToElement(state); lease.Run.Phase = "submit";
        await runs.SaveAsync(lease, "test", "setup", "Lost submit response");
        MakeDue(run.Id); run = await Tick(run.Id);
        Assert.Equal("running", run.Status); Assert.Null(run.Question);
        Assert.Equal("existing-job", SceneVideoLoop.State(run).Clips[0].ProviderJobId);
        Assert.Empty(renderer.Requests);
    }

    [Fact]
    public async Task Clip_stuck_in_post_render_processing_prompts_user_after_finalizing_timeout()
    {
        renderer.ReportQueued = true;
        var run = await Create(seconds: 15);
        for (var i = 0; i < 10 && run.Phase != "poll"; i++) run = await Tick(run.Id);
        Assert.Equal("poll", run.Phase);
        // Align ProviderJobId with the fake Renderer.GetAsync job id ("existing-job").
        MakeDue(run.Id);
        var setupLease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var setupState = SceneVideoLoop.State(setupLease.Run);
        setupState.Clips[0].ProviderJobId = "existing-job";
        setupLease.Run.State = JsonSerializer.SerializeToElement(setupState);
        await runs.SaveAsync(setupLease, "test", "running", "Aligned fake job id");

        renderer.PollStatus = "running";
        renderer.PollProgress = new(null, "Processing video", "The renderer finished. Cynelo is saving and preparing the clip.", DateTimeOffset.UtcNow, true);

        // First poll records FinalizingSinceAt and keeps running.
        MakeDue(run.Id);
        run = await Tick(run.Id);
        Assert.Equal("running", run.Status);
        var state = SceneVideoLoop.State(run);
        Assert.NotNull(state.Clips[0].FinalizingSinceAt);

        // Backdate FinalizingSinceAt past FinalizingTimeoutMinutes (5m) while SubmittedAt is recent (< 45m).
        MakeDue(run.Id);
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        state = SceneVideoLoop.State(lease.Run);
        state.Clips[0].SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        state.Clips[0].FinalizingSinceAt = DateTimeOffset.UtcNow.AddMinutes(-6);
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "running", "Simulated finalizing stall");

        MakeDue(run.Id);
        run = await Tick(run.Id);
        Assert.Equal("waiting", run.Status);
        Assert.Equal("timeout", run.Question!.Kind);
        Assert.Contains("saving and preparing", run.Question.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(run.Question.Choices, c => c.Id == "wait");
        Assert.Contains(run.Question.Choices, c => c.Id == "restart");
    }

    [Fact]
    public async Task Visual_review_improve_visuals_rewrites_prompt_with_critic_feedback_and_regenerates_better_take()
    {
        var run = await ProductionRun(false);
        for (var i = 0; i < 12 && SceneVideoLoop.State(run).Current == 0; i++) run = await ActorTick(run.Id);
        var originalClip1 = JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]);
        critic.Status = "concerns";
        critic.SummaryOverride = "The first clip ends with a slow pan-left, while the second clip opens with a static shot, breaking smooth camera continuation.";
        critic.ConcernsOverride = ["Camera movement discontinuity: first clip ends with slow pan-left, second clip opens static"];
        planner.RevisedVisualPrompt = "Open mid-motion matching the slow pan-left from the oven rack as Baker lifts the Sourdough smoothly onto the warm oak counter in golden morning light.";

        for (var i = 0; i < 8 && run.Status != "waiting"; i++) run = await ActorTick(run.Id);
        Assert.Equal("continuity", run.Question!.Kind);
        Assert.Contains(run.Question.Choices, c => c.Id == "improve-visuals" && c.Label == "Improve visuals using this review · regenerate clip");

        await runs.ReplyAsync(run.Id, run.Revision, new(run.Question.Id, "improve-visuals", "Keep warm morning light on the golden crust"));
        run = await ActorTick(run.Id);
        Assert.Equal("visual-revise", run.Phase);
        Assert.Equal(SceneVideoRoles.Planner, SceneVideoRoles.Owner(run));

        // Execute visual-revise phase (Planner rewrites shot prompt and saves to Scene Memory).
        run = await ActorTick(run.Id);
        Assert.Equal("submit", run.Phase);
        Assert.NotNull(planner.LastVisualRevision);
        Assert.Contains("slow pan-left", planner.LastVisualRevision!.Summary);
        Assert.Contains(planner.LastVisualRevision.Concerns, c => c.Contains("Camera movement discontinuity"));
        Assert.Equal("Keep warm morning light on the golden crust", planner.LastVisualRevision.CreatorNotes);

        var revisedState = SceneVideoLoop.State(run);
        Assert.Equal(planner.RevisedVisualPrompt, revisedState.Clips[1].Prompt);
        Assert.Contains(planner.RevisedVisualPrompt, revisedState.Clips[1].VideoPrompt);
        var savedWorkspace = await memory.GetAsync(run.WorkspaceId);
        Assert.Equal(planner.RevisedVisualPrompt, savedWorkspace.Prompts!.Single(p => p.Id == revisedState.Clips[1].ShotId).Prompt);

        critic.Status = "passed";
        for (var i = 0; i < 12 && !run.IsTerminal; i++) run = await ActorTick(run.Id);
        Assert.Equal("completed", run.Status);
        Assert.Equal(3, renderer.Requests.Count);
        Assert.Contains("Open mid-motion matching the slow pan-left", renderer.Requests[2].Prompt);
        Assert.Equal($"{run.Id}-2-1", renderer.Requests[2].ReplacesJobKey);
        Assert.Equal($"{run.Id}-1-1", renderer.Requests[2].PreviousJobKey);
        Assert.Equal(originalClip1, JsonSerializer.Serialize(SceneVideoLoop.State(run).Clips[0]));
    }

    [Fact]
    public async Task OllamaSceneVideoPlanner_ReviseVisualPrompt_sends_critic_review_camera_motion_and_creator_notes()
    {
        var capturedRequest = "";
        var handler = new CaptureHandler(body =>
        {
            capturedRequest = body;
            return """{"prompt":"Begin in a gentle slow pan-left carrying momentum from the oven rack as Baker lifts the Sourdough onto the oak counter.","rationale":"Matches prior slow pan-left camera motion."}""";
        });
        var clients = new Moq.Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient("SceneVideoPlanner")).Returns(() => new HttpClient(handler, false));
        var ollamaPlanner = new OllamaSceneVideoPlanner(clients.Object);

        var ws = new SceneWorkspace(
            "ws-1", "Bread2Door", DateTimeOffset.UtcNow,
            [new SceneEntity("e1", "Baker", "Character"), new SceneEntity("e2", "Sourdough", "Object")],
            [],
            [new ScenePromptRecord("run-1", "Baker rolls rack out.", "Clip 1", "test", 0, 0, DateTimeOffset.UtcNow, "Video", 15)]);
        var clip1 = new SceneVideoClip
        {
            ShotId = "run-1",
            Prompt = "Baker rolls rack out.",
            DurationSeconds = 15,
            Boundary = new("run-1", "run-1-1", DateTimeOffset.UtcNow, "vision", [13.5, 14.2, 14.9],
                new("observed", "Oven open", "Slow pan-left across golden Sourdough", "Rack handle", "Rack rolled out", "Medium close-up",
                    new("pan-left", "slowly panning left", "slow", "medium close-up", "Continue slow pan-left smoothly")),
                15.0,
                EndingCamera: new("pan-left", -0.08, 0.0, 0.0, "slow", 0.94, true)),
        };
        var clip2 = new SceneVideoClip { ShotId = "run-2", Prompt = "Static shot of Sourdough cooling on counter.", DurationSeconds = 15 };
        var state = new SceneVideoState
        {
            Model = "qwen-test",
            ExpectedSpeechLanguage = "none",
            Current = 1,
            Clips = [clip1, clip2],
            Input = new("r-1", "ws-1", "Bread2Door promo. Use no spoken dialogue.", TotalSeconds: 30, ClipSeconds: 15),
        };
        var feedback = new SceneVisualRevisionContext(
            "The first clip ends with a slow pan-left, while the second clip opens with a static shot.",
            ["Camera movement discontinuity: static opening after slow pan-left"],
            "Make the transition seamless and keep warm natural oven light");

        var revised = await ollamaPlanner.ReviseVisualPromptAsync(ws, state, clip2, feedback, default);

        Assert.Contains("gentle slow pan-left", revised);
        using var outerDoc = JsonDocument.Parse(capturedRequest);
        var userContent = outerDoc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("visualReviewSummary", userContent);
        Assert.Contains("Camera movement discontinuity", userContent);
        Assert.Contains("Make the transition seamless and keep warm natural oven light", userContent);
        Assert.Contains("priorCamera", userContent);
        Assert.Contains("\"forbidSpeech\":true", userContent);
        var systemContent = outerDoc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.Contains("DOWNSTREAM MODELS READ SCENE MEMORY LITERALLY", systemContent);
        Assert.Contains("emotional peak", systemContent);
    }

    private sealed class CaptureHandler(Func<string, string> reply) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            return new(System.Net.HttpStatusCode.OK)
            {
                Content = System.Net.Http.Json.JsonContent.Create(new { message = new { content = reply(body) } }),
            };
        }
    }

    private sealed class Renderer : ISceneVideoRenderer
    {
        public List<string> ResetKeys = [];
        public bool LoseResetResponse;
        public Task<SceneRenderJob> ResetAsync(string key, CancellationToken ct) {
            ResetKeys.Add(key);
            if (LoseResetResponse) throw new HttpRequestException("Reset accepted but response lost");
            return Task.FromResult(new SceneRenderJob("existing-job", "reset"));
        }

        public bool IsConfigured { get; set; } = true;
        public bool LoseResponse;
        public SceneRenderInterventionException? SubmitError;
        public bool ReportQueued;
        public string PollStatus = "running";
        public bool PollFailure;
        public SceneRenderInterventionException? Intervention;
        public SceneRenderProgress? PollProgress;
        public int CheckCount;
        public List<string> Keys = []; public List<SceneRenderRequest> Requests = [];
        public Task<SceneRenderJob> EnsureAsync(string key, SceneRenderRequest request, CancellationToken ct)
        {
            Keys.Add(key); Requests.Add(request);
            if (SubmitError != null) throw SubmitError;
            if (LoseResponse) throw new HttpRequestException("Lost response after submission");
            if (ReportQueued) return Task.FromResult(new SceneRenderJob(key, "queued", References: new(8, 10, 5)));
            return Task.FromResult(new SceneRenderJob(key, "completed", $"https://cynelo.test/video/{request.ClipNumber}.mp4", $"https://cynelo.test/frame/{request.ClipNumber}.jpg"));
        }
        public Task<SceneRenderJob> GetAsync(string key, CancellationToken ct)
        {
            CheckCount++;
            if (Intervention != null) throw Intervention;
            if (PollFailure) throw new HttpRequestException("private upstream detail");
            return Task.FromResult(new SceneRenderJob("existing-job", PollStatus, "https://cynelo.test/completed.mp4", "https://cynelo.test/last.jpg", Progress: PollProgress));
        }
    }
    private sealed class Monitor : IOptionsMonitor<SceneVideoOptions>
    {
        public SceneVideoOptions CurrentValue { get; } = new();
        public SceneVideoOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<SceneVideoOptions, string?> listener) => null;
    }
}
