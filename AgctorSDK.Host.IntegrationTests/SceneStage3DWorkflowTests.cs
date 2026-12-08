using System.Text.Json;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Stage3DWorkflow;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class SceneStage3DWorkflowTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "agctor_stage3d_tests_" + Guid.NewGuid().ToString("N"));
    private readonly SqliteSceneMemoryStore _memory;
    private readonly SqliteAgentRunStore _runs;
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public SceneStage3DWorkflowTests()
    {
        Directory.CreateDirectory(_tempDir);
        _memory = new SqliteSceneMemoryStore(Path.Combine(_tempDir, "scene-memory.db"));
        _runs = new SqliteAgentRunStore(Path.Combine(_tempDir, "agent-runs.db"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task AutoIteratesAfterAttempt1Concern_TargetsSpecialist_AndCommitsSpatialTruthToSceneMemory()
    {
        var workspace = await _memory.CreateAsync("Minimalist Room Story");
        var fakeCynelo3d = new FakeCynelo3DClient();
        var fakeCritic = new ScriptedVisionCritic(
        [
            new Stage3DCritiqueReport(
                Passed: false,
                Score: 64,
                TargetAgent: SceneStage3DRoles.Cinematographer,
                Summary: "Camera is angled 22 deg right instead of straight-on ArchitecturalLock.",
                Issues: ["Switch shot_1 framingMode to ArchitecturalLock"],
                ConcreteFixes: ["Set framingMode=ArchitecturalLock and azimuthOffsetDeg=0"]),
            new Stage3DCritiqueReport(
                Passed: true,
                Score: 95,
                TargetAgent: SceneStage3DRoles.Cinematographer,
                Summary: "Straight-on room composition and tabletop mug verified.",
                Issues: [],
                ConcreteFixes: [])
        ]);

        var loop = CreateLoop(fakeCynelo3d, fakeCritic);
        var run = await CreateQueuedStage3DRunAsync(workspace.Id, "req-auto-1", "Maya enters the minimalist room with a wooden table and coffee mug.");

        // Drive until terminal or waiting
        bool sawCanIntervene = false;
        for (int i = 0; i < 30; i++)
        {
            var lease = await _runs.ClaimAsync(TimeSpan.FromSeconds(30));
            if (lease == null) break;
            await loop.StepAsync(lease, CancellationToken.None);
            var snap = (await _runs.GetAsync(run.Id))!;
            if (SceneStage3DLoop.State(snap).CanIntervene)
                sawCanIntervene = true;
            if (snap.IsTerminal || snap.Status == "waiting") break;
        }

        var completed = (await _runs.GetAsync(run.Id))!;
        Assert.Equal("completed", completed.Status);
        Assert.True(sawCanIntervene, "CanIntervene should flip true as soon as Attempt 1 fails critic review.");
        Assert.Equal(2, fakeCynelo3d.CompileCalls);

        // Verify Scene Memory spatial truth was committed cleanly!
        var blueprints = await _memory.ReadSetBlueprintsAsync(workspace.Id);
        Assert.Single(blueprints);
        Assert.Equal(4.8, blueprints[0].WidthMeters, 1);

        var profiles = await _memory.ReadEntitySpatialProfilesAsync(workspace.Id);
        Assert.Contains(profiles, p => p.EntityId == "mug_1");

        var stagings = await _memory.ReadShotStagingsAsync(workspace.Id);
        Assert.Single(stagings);
        Assert.Equal(2, stagings[0].StageRevision);
        Assert.Equal(95, stagings[0].QualityScore);
    }

    [Fact]
    public async Task InterveneButton_PausesCleanlyBetweenSteps_AndResumesWithCreatorGuidance()
    {
        var workspace = await _memory.CreateAsync("Intervene Story");
        var fakeCynelo3d = new FakeCynelo3DClient();
        var fakeCritic = new ScriptedVisionCritic(
        [
            new Stage3DCritiqueReport(false, 60, SceneStage3DRoles.Blocking, "Chair is on wrong side.", ["Move chair left"], ["Move chair left"]),
            new Stage3DCritiqueReport(true, 93, SceneStage3DRoles.Blocking, "Verified after creator guidance.", [], [])
        ]);

        var loop = CreateLoop(fakeCynelo3d, fakeCritic);
        var run = await CreateQueuedStage3DRunAsync(workspace.Id, "req-intervene-1", "Maya sits at the table.");

        // Run through Attempt 1 triage (where Attempt becomes 2 and CanIntervene = true)
        for (int i = 0; i < 12; i++)
        {
            var lease = await _runs.ClaimAsync(TimeSpan.FromSeconds(30));
            Assert.NotNull(lease);
            await loop.StepAsync(lease!, CancellationToken.None);
            var snap = (await _runs.GetAsync(run.Id))!;
            if (SceneStage3DLoop.State(snap).Attempt == 2) break;
        }

        // User clicks [Intervene] button out-of-band!
        var flagged = await _runs.RequestInterventionAsync(run.Id, "Place chair on the left side facing east.");
        Assert.True(flagged.InterveneRequested);

        // Next worker tick consumes the intervention and pauses cleanly with stage3d-intervene
        var pauseLease = await _runs.ClaimAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(pauseLease);
        await loop.StepAsync(pauseLease!, CancellationToken.None);

        var paused = (await _runs.GetAsync(run.Id))!;
        Assert.Equal("waiting", paused.Status);
        Assert.Equal("stage3d-intervene", paused.Question?.Kind);
        Assert.Equal("user_intervened", paused.Question?.Code);

        // Creator replies "continue" -> finishes Attempt 2 -> completed!
        await _runs.ReplyAsync(paused.Id, paused.Revision, new AgentReply(paused.Question!.Id, "continue", "Keep low angle"));
        for (int i = 0; i < 15; i++)
        {
            var lease = await _runs.ClaimAsync(TimeSpan.FromSeconds(30));
            if (lease == null) break;
            await loop.StepAsync(lease, CancellationToken.None);
            var snap = (await _runs.GetAsync(run.Id))!;
            if (snap.IsTerminal) break;
        }

        var done = (await _runs.GetAsync(run.Id))!;
        Assert.Equal("completed", done.Status);
    }

    [Fact]
    public async Task ThreeFailedAttempts_StopsWithoutLooping_ExplainsWhy_AndRestoresBestAttempt()
    {
        var workspace = await _memory.CreateAsync("Escalation Story");
        var fakeCynelo3d = new FakeCynelo3DClient();
        var fakeCritic = new ScriptedVisionCritic(
        [
            new Stage3DCritiqueReport(false, 58, SceneStage3DRoles.Cinematographer, "Too tight.", ["Pull camera back"], ["Pull back"], "Room depth 3.8m clips 85mm wide shot."),
            new Stage3DCritiqueReport(false, 86, SceneStage3DRoles.Cinematographer, "Close match, minor wall clip.", ["Widen lens to 24mm"], ["Use 24mm"], "Room depth 3.8m clips 50mm wide shot."),
            new Stage3DCritiqueReport(false, 70, SceneStage3DRoles.Blocking, "Table shifted too far.", ["Recenter table"], ["Recenter"], "Room depth 3.8m conflicts with 50mm wide framing.")
        ]);

        var loop = CreateLoop(fakeCynelo3d, fakeCritic);
        var run = await CreateQueuedStage3DRunAsync(workspace.Id, "req-escalate-1", "50mm wide establishing shot inside a tiny 3.8m room.");

        for (int i = 0; i < 40; i++)
        {
            var lease = await _runs.ClaimAsync(TimeSpan.FromSeconds(30));
            if (lease == null) break;
            await loop.StepAsync(lease, CancellationToken.None);
            var snap = (await _runs.GetAsync(run.Id))!;
            if (snap.Status == "waiting" || snap.IsTerminal) break;
        }

        var waiting = (await _runs.GetAsync(run.Id))!;
        Assert.Equal("waiting", waiting.Status);
        Assert.Equal("stage3d-escalation", waiting.Question?.Kind);
        Assert.Equal("max_attempts_reached", waiting.Question?.Code);
        Assert.Equal(3, fakeCynelo3d.CompileCalls); // Strictly 3 attempts, zero infinite loop!
        Assert.Contains("Attempt #2", waiting.Question!.Prompt);
        Assert.Contains("86/100", waiting.Question.Prompt);

        // Creator chooses "accept_best" -> restores Attempt #2 and commits to Scene Memory!
        await _runs.ReplyAsync(waiting.Id, waiting.Revision, new AgentReply(waiting.Question.Id, "accept_best", null));
        for (int i = 0; i < 10; i++)
        {
            var lease = await _runs.ClaimAsync(TimeSpan.FromSeconds(30));
            if (lease == null) break;
            await loop.StepAsync(lease, CancellationToken.None);
            if ((await _runs.GetAsync(run.Id))!.IsTerminal) break;
        }

        var finished = (await _runs.GetAsync(run.Id))!;
        Assert.Equal("completed", finished.Status);
        Assert.Equal(4, fakeCynelo3d.CompileCalls); // 4th compile restored Attempt #2's document!
        var stagings = await _memory.ReadShotStagingsAsync(workspace.Id);
        Assert.Single(stagings);
        Assert.Equal(4, stagings[0].StageRevision);
    }

    [Fact]
    public async Task IndependentVideoAndStage3DGraphs_CoexistOnSameWorkspace_AndCommunicateOverGraphBridge()
    {
        var workspace = await _memory.CreateAsync("Dual Graph Story");

        var videoRun = await _runs.CreateAsync(new AgentRun
        {
            RequestId = "req-vid-1",
            RequestHash = "H1",
            ScenarioId = "scene-video-chain",
            Workflow = "scene-video",
            WorkspaceId = workspace.Id,
            Status = "waiting",
            Phase = "plan",
            State = JsonSerializer.SerializeToElement(new { })
        });

        // Duplicate scene-video-chain run on same workspace MUST still be rejected!
        await Assert.ThrowsAsync<InvalidOperationException>(() => _runs.CreateAsync(new AgentRun
        {
            RequestId = "req-vid-dup",
            RequestHash = "H2",
            ScenarioId = "scene-video-chain",
            Workflow = "scene-video",
            WorkspaceId = workspace.Id,
            Status = "queued",
            Phase = "plan",
            State = JsonSerializer.SerializeToElement(new { })
        }));

        // Independent scene-stage-3d run on the EXACT SAME workspace succeeds!
        var stage3dRun = await CreateQueuedStage3DRunAsync(workspace.Id, "req-3d-peer", "Solve 3D blocking for Shot 1", peerVideoRunId: videoRun.Id);

        var fakeCynelo3d = new FakeCynelo3DClient();
        var fakeCritic = new ScriptedVisionCritic([new Stage3DCritiqueReport(true, 96, SceneStage3DRoles.Cinematographer, "Verified.", [], [])]);
        var loop = CreateLoop(fakeCynelo3d, fakeCritic);

        for (int i = 0; i < 20; i++)
        {
            var lease = await _runs.ClaimAsync(TimeSpan.FromSeconds(30));
            if (lease == null) break;
            if (lease.Run.Id == stage3dRun.Id)
                await loop.StepAsync(lease, CancellationToken.None);
            if ((await _runs.GetAsync(stage3dRun.Id))!.IsTerminal) break;
        }

        // Verify 3D Director sent a typed handoff envelope directly to Video Director's inbox!
        var inbox = await _runs.ConsumeInboxAsync(videoRun.Id);
        Assert.Single(inbox);
        Assert.Equal("handoff", inbox[0].Kind);
        Assert.Equal("stage-verified", inbox[0].Intent);
        Assert.Equal("stage_test_1", inbox[0].StageId);

        // Verify BOTH live graphs display the peer-graph link node & communication edge!
        var stageGraph = await _runs.GraphAsync(stage3dRun.Id);
        Assert.Contains(stageGraph.Nodes, n => n.Id == "Video Graph" && n.Kind == "peer-graph");
        var videoGraph = await _runs.GraphAsync(videoRun.Id);
        Assert.Contains(videoGraph.Nodes, n => n.Id == "3D Stage Graph" && n.Kind == "peer-graph");
    }

    private SceneStage3DLoop CreateLoop(FakeCynelo3DClient cynelo3d, ScriptedVisionCritic critic)
    {
        var opts = new StaticOptionsMonitor<Stage3DOptions>(new Stage3DOptions { MaxAutoIterations = 3, RequestVisualSnapshots = false });
        return new SceneStage3DLoop(
            _runs,
            _memory,
            new StubArchitect(),
            new StubBlocker(),
            new StubCinematographer(),
            cynelo3d,
            critic,
            opts,
            NullLogger<SceneStage3DLoop>.Instance,
            _runs);
    }

    private async Task<AgentRun> CreateQueuedStage3DRunAsync(string workspaceId, string requestId, string prompt, string? peerVideoRunId = null)
    {
        var input = new StartStage3DRun(requestId, prompt, WorkspaceId: workspaceId, PeerVideoRunId: peerVideoRunId);
        var state = new SceneStage3DState
        {
            Input = input,
            Model = "gemma4:latest",
            StoryName = "Test 3D Story",
            MaxAutoIterations = 3
        };
        return await _runs.CreateAsync(new AgentRun
        {
            RequestId = requestId,
            RequestHash = requestId,
            ScenarioId = SceneStage3DScenario.ScenarioId,
            Workflow = SceneStage3DScenario.WorkflowName,
            WorkspaceId = workspaceId,
            Status = "queued",
            Phase = "initialize",
            PeerRunId = peerVideoRunId,
            PeerScenarioId = peerVideoRunId == null ? null : "scene-video-chain",
            State = JsonSerializer.SerializeToElement(state, WebJson)
        });
    }

    private sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;
        public T Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class StubArchitect : IStage3DSetArchitect
    {
        public Task<JsonElement> DesignSetAndAssetsAsync(SceneWorkspace w, IReadOnlyList<SceneSetBlueprint> b, IReadOnlyList<SceneEntitySpatialProfile> p, SceneStage3DState s, CancellationToken ct) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new
            {
                title = "Minimalist Room",
                durationSec = 8.0,
                set = new { name = "Studio", environmentType = "InteriorRoom", width = 4.8, depth = 5.2, height = 3.1, atmosphere = "warm" },
                entities = new object[]
                {
                    new { id = "maya", name = "Maya", kind = "Character", shape = "Mannequin", scale = new { x = 0.55, y = 1.75, z = 0.35 } },
                    new { id = "table_1", name = "Table", kind = "Furniture", shape = "Table", scale = new { x = 1.5, y = 0.78, z = 0.85 } },
                    new { id = "mug_1", name = "Mug", kind = "Prop", shape = "Mug", scale = new { x = 0.11, y = 0.13, z = 0.11 } }
                }
            }, WebJson));
    }

    private sealed class StubBlocker : IStage3DSpatialBlocker
    {
        public Task<JsonElement> PlanBlockingAndActionsAsync(SceneWorkspace w, IReadOnlyList<SceneShotStaging> p, SceneStage3DState s, CancellationToken ct) =>
            Task.FromResult(s.DraftDocument ?? JsonSerializer.SerializeToElement(new { }, WebJson));
    }

    private sealed class StubCinematographer : IStage3DCinematographer
    {
        public Task<JsonElement> PlanCinematographyAsync(SceneWorkspace w, IReadOnlyList<SceneShotStaging> p, SceneStage3DState s, CancellationToken ct)
        {
            var doc = JsonSerializer.Deserialize<Dictionary<string, object?>>(s.DraftDocument!.Value.GetRawText(), WebJson)!;
            doc["shots"] = new object[]
            {
                new { id = "shot_1", startSec = 0.0, endSec = 8.0, shotSize = "WS", angle = "EyeLevel", movement = "DollyIn", framingMode = "ArchitecturalLock", lensMm = 28.0, targetEntityId = "maya" }
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(doc, WebJson));
        }
    }

    private sealed class FakeCynelo3DClient : ICynelo3DClient
    {
        public int CompileCalls { get; private set; }

        public Task<JsonElement?> GetStageAsync(string stageId, string? baseUrlOverride, CancellationToken ct) =>
            Task.FromResult<JsonElement?>(null);

        public Task<Cynelo3DCompileOutcome> CompileAsync(
            string? existingStageId,
            JsonElement document,
            object? sceneMemorySeed,
            IReadOnlyList<Stage3DReferenceImage>? referenceImages,
            string summaryNote,
            string progressLabel,
            string? baseUrlOverride,
            CancellationToken ct)
        {
            CompileCalls++;
            var id = existingStageId ?? "stage_test_1";
            var diag = JsonSerializer.SerializeToElement(new
            {
                qualityScore = 92,
                entities = new object[]
                {
                    new { entityId = "mug_1", endPosition = new { x = 0.0, y = 0.78, z = -1.8 }, contactState = "on_surface:table_1" }
                },
                shots = new object[]
                {
                    new
                    {
                        shotId = "shot_1",
                        startSec = 0.0,
                        endSec = 8.0,
                        shotSize = "WS",
                        angle = "EyeLevel",
                        movement = "DollyIn",
                        framingMode = "ArchitecturalLock",
                        targetEntityId = "maya",
                        measuredMotionDirection = "dolly-in",
                        samples = new object[]
                        {
                            new { label = "opening", lensMm = 28.0, pitchDeg = 2.0, azimuthDeg = 0.0, cameraPosition = new { x = 0.0, y = 1.4, z = 2.2 }, cameraLookAt = new { x = 0.0, y = 1.2, z = -1.0 } }
                        }
                    }
                },
                issues = Array.Empty<object>()
            }, WebJson);

            return Task.FromResult(new Cynelo3DCompileOutcome(
                id,
                CompileCalls,
                $"/api/stages/{id}/model.glb?rev={CompileCalls}",
                document.Clone(),
                JsonSerializer.SerializeToElement(new { durationSec = 8.0 }, WebJson),
                diag));
        }

        public Task<Cynelo3DDiagnosticBundle> GetDiagnosticsAsync(string stageId, bool includeSnapshots, string? baseUrlOverride, CancellationToken ct)
        {
            var diag = JsonSerializer.SerializeToElement(new { qualityScore = 92, issues = Array.Empty<object>() }, WebJson);
            return Task.FromResult(new Cynelo3DDiagnosticBundle(stageId, CompileCalls, diag, []));
        }
    }

    private sealed class ScriptedVisionCritic(IReadOnlyList<Stage3DCritiqueReport> script) : IStage3DVisionCritic
    {
        private int _idx;

        public Task<Stage3DCritiqueReport> EvaluateAsync(SceneStage3DState state, Cynelo3DDiagnosticBundle bundle, CancellationToken ct)
        {
            var item = script[Math.Min(_idx, script.Count - 1)];
            _idx++;
            return Task.FromResult(item);
        }

        public Task<string> ExplainThreeAttemptFailureAsync(SceneStage3DState state, CancellationToken ct)
        {
            var best = state.BestCandidate;
            return Task.FromResult($"Paused after 3 attempts: {state.LatestCritique?.RootCauseExplanation} Attempt #{best?.Attempt} (score {best?.Score}/100) got closest.");
        }
    }
}
