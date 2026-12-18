using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Stage3DWorkflow;
using Microsoft.Extensions.Logging;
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
        Assert.Equal(10, stagings[0].DurationSeconds); // document.durationSec was JSON null
        Assert.Equal(3, stagings[0].CameraShots.Count);
        Assert.Null(stagings[0].CameraShots[0].TransitionDurationSec);
        Assert.Equal(1.4, stagings[0].CameraShots[1].TransitionDurationSec);
        Assert.Equal(0, stagings[0].CameraShots[2].StartSec); // startSec JSON null
        Assert.Equal(35, stagings[0].CameraShots[1].LensMm); // sample lensMm JSON null
        Assert.Equal("s1", stagings[0].CameraShots[0].CameraShotId); // shotId JSON null
        Assert.Equal("MS", stagings[0].CameraShots[0].ShotSize); // shotSize JSON null
        Assert.Equal("", stagings[0].CameraShots[0].CameraDescription); // measuredMotionDirection JSON null
        Assert.Equal(new SceneVec3(0, 1.5, 4), stagings[0].CameraShots[0].StartPosition); // cameraPosition JSON null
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
    public async Task StructuredCriticFindings_DirectorRetriesSpecialists_WithoutAskingHuman()
    {
        var workspace = await _memory.CreateAsync("Self Heal Story");
        var pitch = Stage3DDirectorRepairRouter.FromTelemetry("pitch_too_steep", SceneStage3DRoles.Cinematographer, "s2", "Camera pitch 72°");
        var wall = Stage3DDirectorRepairRouter.FromTelemetry("backdrop_out_of_frame", SceneStage3DRoles.Blocking, "s3", "Projection wall out of frame");
        var fail = new Stage3DCritiqueReport(
            false, 38, SceneStage3DRoles.Cinematographer, "Steep pitch and missing wall.",
            ["Camera pitch 72°", "Projection wall out of frame"],
            [pitch.Fix, wall.Fix],
            Findings: [pitch, wall]);
        var pass = new Stage3DCritiqueReport(true, 92, SceneStage3DRoles.Cinematographer, "Camera and wall verified.", [], [], Findings: []);

        var fakeCynelo3d = new FakeCynelo3DClient();
        var cine = new RecordingCinematographer();
        var blocker = new RecordingBlocker();
        var loop = CreateLoop(fakeCynelo3d, new ScriptedVisionCritic([fail, fail, fail, pass]), cine, blocker);
        var run = await CreateQueuedStage3DRunAsync(workspace.Id, "req-selfheal-1", "Heroic close-up of Maya by the projection wall.");

        for (int i = 0; i < 40; i++)
        {
            var lease = await _runs.ClaimAsync(TimeSpan.FromSeconds(30));
            if (lease == null) break;
            await loop.StepAsync(lease, CancellationToken.None);
            var snap = (await _runs.GetAsync(run.Id))!;
            if (snap.IsTerminal || snap.Status == "waiting") break;
        }

        var done = (await _runs.GetAsync(run.Id))!;
        Assert.Equal("completed", done.Status);
        Assert.Null(done.Question);
        Assert.True(fakeCynelo3d.CompileCalls >= 4, $"expected a self-heal compile, got {fakeCynelo3d.CompileCalls}");
        Assert.Contains(cine.Orders, o => o.Any(f => f.Code == "pitch_too_steep"));
        Assert.Contains(blocker.Orders, o => o.Any(f => f.Code == "backdrop_out_of_frame"));
        var graph = await _runs.GraphAsync(run.Id);
        Assert.Contains(graph.Edges, e => e.Operation == "repair-order" && e.From == SceneStage3DRoles.Director);
    }

    [Fact]
    public void CloneDraft_ThirtySecondPromo_StampsFilmLengthNotDefaultTen()
    {
        const string prompt =
            "cohesive 30-second photorealistic cinematic promo in 3 continuous 10-second shots. Clip 1 (0-10s), Clip 2 (10-20s), Clip 3 (20-30s).";
        var state = new SceneStage3DState
        {
            StoryName = "Promo",
            Input = new StartStage3DRun("req_30s", prompt, AutoDuration: true)
        };
        Assert.Equal(30, Stage3DOllamaHelper.ResolvedDurationSec(state));
        Assert.True(Stage3DOllamaHelper.HasResolvedDuration(state));
        var draft = Stage3DOllamaHelper.CloneDraftOrDefault(state);
        Assert.Equal(30, draft["durationSec"]!.GetValue<double>());
        Assert.False(draft["autoDuration"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Cinematographer_FallsBackToThreeTenSecondShots_ForThirtySecondPromo()
    {
        const string prompt =
            "cohesive 30-second photorealistic cinematic promo in 3 continuous 10-second shots. Clip 1 (0-10s), Clip 2 (10-20s), Clip 3 (20-30s).";
        var cine = new OllamaStage3DCinematographer(new ThrowingHttpFactory());
        var ws = await _memory.CreateAsync("Thirty Second Promo");
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("req_30s", prompt, WorkspaceId: ws.Id, DurationSeconds: 30, AutoDuration: false),
            DraftDocument = JsonSerializer.SerializeToElement(new
            {
                title = "Promo",
                durationSec = 30.0,
                originalPrompt = prompt,
                entities = new object[] { new { id = "maya", name = "Maya", kind = "Character" } },
                actionClips = Array.Empty<object>()
            }, WebJson)
        };

        var doc = await cine.PlanCinematographyAsync(ws, [], state, CancellationToken.None);
        var shots = doc.GetProperty("shots").EnumerateArray().ToList();
        Assert.Equal(3, shots.Count);
        Assert.Equal(0, shots[0].GetProperty("startSec").GetDouble());
        Assert.Equal(10, shots[0].GetProperty("endSec").GetDouble());
        Assert.Equal(10, shots[1].GetProperty("startSec").GetDouble());
        Assert.Equal(20, shots[1].GetProperty("endSec").GetDouble());
        Assert.Equal(20, shots[2].GetProperty("startSec").GetDouble());
        Assert.Equal(30, shots[2].GetProperty("endSec").GetDouble());
        Assert.Equal(30, doc.GetProperty("durationSec").GetDouble());
    }

    [Fact]
    public async Task CompileException_LandsOnDirectorCard_AndActivityLog()
    {
        const string realError = "surfaceU bind failed at actionClips[2]";
        var workspace = await _memory.CreateAsync("Compile Error Story");
        var log = new ListLogger<SceneStage3DLoop>();
        var loop = CreateLoop(
            new ThrowingCynelo3DClient(new InvalidOperationException(realError)),
            new ScriptedVisionCritic([new Stage3DCritiqueReport(true, 90, SceneStage3DRoles.Cinematographer, "ok", [], [])]),
            logger: log);
        var run = await CreateQueuedStage3DRunAsync(workspace.Id, "req-compile-err-1", "Maya walks to the projection wall.");

        for (var i = 0; i < 12; i++)
        {
            AgentRunLease? lease = null;
            for (var w = 0; w < 40 && lease is null; w++)
            {
                lease = await _runs.ClaimAsync(TimeSpan.FromSeconds(30));
                if (lease is null) await Task.Delay(200);
            }
            if (lease is null) break;
            await loop.StepAsync(lease, CancellationToken.None);
            var snap = (await _runs.GetAsync(run.Id))!;
            if (snap.Status == "waiting") break;
        }

        var waiting = (await _runs.GetAsync(run.Id))!;
        Assert.Equal("waiting", waiting.Status);
        Assert.Equal("step_failed", waiting.Question?.Code);
        Assert.Contains(realError, waiting.Question!.Prompt);
        Assert.Contains(realError, waiting.Summary);
        Assert.Contains("compile", waiting.Question.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Cynelo3D or Ollama could not be reached", waiting.Question.Prompt);

        var events = await _runs.EventsAsync(run.Id);
        Assert.Contains(events, e => e.Kind == "activity" && e.Message.Contains(realError, StringComparison.Ordinal));
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Error && (e.Exception?.Message.Contains(realError) == true || e.Message.Contains(realError)));
    }

    [Fact]
    public async Task CompileHttp500_IsNotLabeledUnreachable_AndKeepsBody()
    {
        var workspace = await _memory.CreateAsync("Compile 500 Story");
        var ex = new HttpRequestException(
            "Cynelo3D http://127.0.0.1:5090/api/stages/compile returned 500: pitch clamp overflow",
            inner: null,
            statusCode: System.Net.HttpStatusCode.InternalServerError);
        var loop = CreateLoop(
            new ThrowingCynelo3DClient(ex),
            new ScriptedVisionCritic([new Stage3DCritiqueReport(true, 90, SceneStage3DRoles.Cinematographer, "ok", [], [])]));
        var run = await CreateQueuedStage3DRunAsync(workspace.Id, "req-compile-500-1", "Maya at the wall.");

        for (var i = 0; i < 12; i++)
        {
            AgentRunLease? lease = null;
            for (var w = 0; w < 40 && lease is null; w++)
            {
                lease = await _runs.ClaimAsync(TimeSpan.FromSeconds(30));
                if (lease is null) await Task.Delay(200);
            }
            if (lease is null) break;
            await loop.StepAsync(lease, CancellationToken.None);
            var snap = (await _runs.GetAsync(run.Id))!;
            if (snap.Status == "waiting") break;
        }

        var waiting = (await _runs.GetAsync(run.Id))!;
        Assert.Equal("waiting", waiting.Status);
        Assert.Contains("pitch clamp overflow", waiting.Question!.Prompt);
        Assert.DoesNotContain("Cynelo3D or Ollama could not be reached", waiting.Question.Prompt);
        Assert.Contains("The current 3D step encountered an error", waiting.Question.Prompt);
    }

    [Fact]
    public async Task VisionCritic_TelemetryCodes_BecomeDirectorFindings()
    {
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("req_findings", "Heroic close-up by the projection wall."),
            Model = "gemma4:latest"
        };
        var diag = JsonSerializer.SerializeToElement(new
        {
            qualityScore = 38,
            issues = new object[]
            {
                new { code = "pitch_too_steep", severity = "error", targetAgent = "Cinematographer", shotId = "s2", message = "pitch 72° top-down" },
                new { code = "backdrop_out_of_frame", severity = "error", targetAgent = "Spatial Blocking agent", shotId = "s3", message = "projection wall out of frame" }
            }
        }, WebJson);
        var critic = new OllamaStage3DVisionCritic(new QueuedOllamaHttpClientFactory(new Queue<string>()));
        var report = await critic.EvaluateAsync(state, new Cynelo3DDiagnosticBundle("stage_1", 1, diag, []), CancellationToken.None);
        Assert.False(report.Passed);
        Assert.NotNull(report.Findings);
        Assert.Contains(report.Findings!, f => f.Code == "pitch_too_steep" && f.TargetAgent == SceneStage3DRoles.Cinematographer);
        Assert.Contains(report.Findings!, f => f.Code == "backdrop_out_of_frame" && f.TargetAgent == SceneStage3DRoles.Blocking);
        Assert.Contains(report.ConcreteFixes, f => f.Contains("pitchOffsetDeg", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Cinematographer_AppliesDirectorDollyRepairFinding()
    {
        var ws = await _memory.CreateAsync("Studio");
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("req_repair_dolly", "Dolly in on Maya.", WorkspaceId: ws.Id, DurationSeconds: 5.0),
            Model = "qwen4:35b-a3b",
            PendingRepairs =
            [
                Stage3DDirectorRepairRouter.FromTelemetry("dolly_not_forward", SceneStage3DRoles.Cinematographer, "s1")
            ],
            DraftDocument = JsonSerializer.SerializeToElement(new
            {
                durationSec = 5.0,
                entities = new[] { new { id = "maya", name = "Maya", kind = "Character", shape = "Mannequin" } },
                shots = Array.Empty<object>()
            }, WebJson)
        };
        var factory = new QueuedOllamaHttpClientFactory(new Queue<string>(
        [
            """{"message":{"content":"{\"shots\":[{\"id\":\"s1\",\"startSec\":0,\"endSec\":5,\"shotSize\":\"WS\",\"movement\":\"TruckRight\",\"azimuthOffsetDeg\":90,\"framingMode\":\"SubjectTrack\",\"targetEntityId\":\"maya\"}]}"}}"""
        ]));
        var cinematographer = new OllamaStage3DCinematographer(factory);
        state.DraftDocument = await cinematographer.PlanCinematographyAsync(ws, [], state, CancellationToken.None);
        var shot = state.DraftDocument.Value.GetProperty("shots")[0];
        Assert.Equal("DollyIn", shot.GetProperty("movement").GetString());
        Assert.Equal(0, shot.GetProperty("azimuthOffsetDeg").GetDouble());
    }

    [Fact]
    public async Task Cinematographer_ShotSpecificRepair_DoesNotChangeOtherShots()
    {
        var ws = await _memory.CreateAsync("Studio");
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("req_repair_s2", "Maya stands in the studio.", WorkspaceId: ws.Id, DurationSeconds: 8.0),
            Model = "qwen4:35b-a3b",
            PendingRepairs =
            [
                Stage3DDirectorRepairRouter.FromTelemetry("dolly_not_forward", SceneStage3DRoles.Cinematographer, "s2")
            ],
            DraftDocument = JsonSerializer.SerializeToElement(new
            {
                durationSec = 8.0,
                entities = new[] { new { id = "maya", name = "Maya", kind = "Character", shape = "Mannequin" } },
                shots = Array.Empty<object>()
            }, WebJson)
        };
        var factory = new QueuedOllamaHttpClientFactory(new Queue<string>(
        [
            """
            {"message":{"content":"{\"shots\":[{\"id\":\"s1\",\"startSec\":0,\"endSec\":3,\"shotSize\":\"WS\",\"movement\":\"TruckLeft\",\"azimuthOffsetDeg\":10,\"framingMode\":\"SubjectTrack\",\"targetEntityId\":\"maya\"},{\"id\":\"s2\",\"startSec\":3,\"endSec\":6,\"shotSize\":\"MS\",\"movement\":\"TruckRight\",\"azimuthOffsetDeg\":20,\"framingMode\":\"SubjectTrack\",\"targetEntityId\":\"maya\"},{\"id\":\"s3\",\"startSec\":6,\"endSec\":8,\"shotSize\":\"MCU\",\"movement\":\"Follow\",\"azimuthOffsetDeg\":15,\"framingMode\":\"SubjectTrack\",\"targetEntityId\":\"maya\"}]}"}}
            """
        ]));
        var cinematographer = new OllamaStage3DCinematographer(factory);
        state.DraftDocument = await cinematographer.PlanCinematographyAsync(ws, [], state, CancellationToken.None);
        var shots = state.DraftDocument.Value.GetProperty("shots").EnumerateArray().ToArray();
        Assert.Equal(3, shots.Length);

        Assert.Equal("DollyIn", shots[1].GetProperty("movement").GetString());
        Assert.Equal(0, shots[1].GetProperty("azimuthOffsetDeg").GetDouble());

        Assert.Equal("TruckLeft", shots[0].GetProperty("movement").GetString());
        Assert.Equal(10, shots[0].GetProperty("azimuthOffsetDeg").GetDouble());
        Assert.Equal("Follow", shots[2].GetProperty("movement").GetString());
        Assert.Equal(15, shots[2].GetProperty("azimuthOffsetDeg").GetDouble());
    }

    [Theory]
    [InlineData("Six shots with continuous lighting.", true, false, true)]
    [InlineData("A single continuous take.", true, false, false)]
    [InlineData("No hard cuts.", true, false, false)]
    [InlineData("Six shots.", false, false, false)]
    [InlineData("Six shots.", true, true, false)]
    public async Task FramingRepair_UsesBothFailedBoundaries_AndProtectsCameraIntent(
        string prompt, bool middleVisible, bool edited, bool shouldRepair)
    {
        object Sample(string label, bool inFrame) =>
            new { label, projections = new[] { new { entityId = "actor", inFrame } } };
        object Trace(string shotId, bool opening, bool ending) =>
            new { shotId, targetEntityId = "actor", samples = new[]
                { Sample("opening", opening), Sample("middle", middleVisible), Sample("ending", ending) } };
        var diagnostics = JsonSerializer.SerializeToElement(new
        {
            qualityScore = 40,
            shots = new[] { Trace("s3", true, false), Trace("s5", false, true) },
            issues = new[]
            {
                new { code = "target_out_of_frame", severity = "error", shotId = "s3", targetAgent = "Cinematographer" },
                new { code = "angle_not_high", severity = "warning", shotId = "s4", targetAgent = "Cinematographer" },
                new { code = "target_out_of_frame", severity = "error", shotId = "s5", targetAgent = "Cinematographer" }
            }
        });
        var original = JsonSerializer.SerializeToElement(new
        {
            shots = Enumerable.Range(1, 6).Select(i => new {
                id = $"s{i}", startSec = (i - 1) * 10, endSec = i * 10, targetEntityId = i == 4 ? "tower" : "actor",
                movement = i == 5 ? "DollyIn" : "Follow", continuityIn = "Blend", cameraEdited = edited && i == 5
            })
        });
        var state = new SceneStage3DState
        {
            Input = new("camera", prompt), Attempt = 4, DraftDocument = original, LatestDiagnostics = diagnostics
        };
        var critic = new OllamaStage3DVisionCritic(new QueuedOllamaHttpClientFactory(new Queue<string>()));
        var report = await critic.EvaluateAsync(state, new("stage", 4, diagnostics, []), CancellationToken.None);
        var framing = report.Findings!.Where(f => f.Code == "target_out_of_frame").ToArray();
        Assert.Equal(new[] { "s3", "s5" }, framing.Select(f => f.ShotId));
        Assert.Equal(shouldRepair, Stage3DTransitionRepair.TryApply(state));
        var result = state.DraftDocument!.Value.GetProperty("shots");
        for (int i = 0; i < 6; i++)
        {
            var expected = JsonNode.Parse(original.GetProperty("shots")[i].GetRawText())!;
            if (shouldRepair && i is 3 or 4)
            {
                expected["explicitCutIn"] = true;
                expected["continuityIn"] = "Cut";
            }
            Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(result[i].GetRawText())));
        }
        state.LatestCritique = report with { Findings = framing };
        Assert.Equal(4, state.DisplayAttemptLimit);
        Assert.Contains("4 attempts", await critic.ExplainThreeAttemptFailureAsync(state, CancellationToken.None));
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

    [Theory]
    [InlineData("not-json")]
    [InlineData("{}")]
    [InlineData("{\"entities\":[{}]}")]
    public async Task EmptyArchitectResponseDoesNotCompileAStockSceneOrReuseADraft(string content)
    {
        var ws = await _memory.CreateAsync("Night");
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("robot", "A robot watches the city light up street by street.", WorkspaceId: ws.Id),
            Model = "test", StoryName = "Night"
        };
        var response = JsonSerializer.Serialize(new { message = new { content } });
        var architect = new OllamaStage3DSetArchitect(new QueuedOllamaHttpClientFactory(new Queue<string>([response, response])));
        await Assert.ThrowsAsync<JsonException>(() => architect.DesignSetAndAssetsAsync(ws, [], [], state, default));
        state.DraftDocument = JsonSerializer.SerializeToElement(new { entities = new[] { new { id = "old", shape = "Mannequin" } } });
        await Assert.ThrowsAsync<JsonException>(() => architect.DesignSetAndAssetsAsync(ws, [], [], state, default));
    }

    [Fact]
    public async Task StreetDoesNotCreateATreeAndMissingScriptActionsDoNotStartAWalk()
    {
        var ws = await _memory.CreateAsync("Night");
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("robot", "Shot 1 (0-10s) A robot stands motionless. Lights appear street by street.", WorkspaceId: ws.Id),
            Model = "test", StoryName = "Night"
        };
        var design = JsonSerializer.Serialize(new { entities = new[] { new { id = "bot", name = "Robot", kind = "Character", shape = "Box" } } });
        var factory = new QueuedOllamaHttpClientFactory(new Queue<string>([
            JsonSerializer.Serialize(new { message = new { content = design } }),
            JsonSerializer.Serialize(new { message = new { content = "{}" } })
        ]));
        state.DraftDocument = await new OllamaStage3DSetArchitect(factory).DesignSetAndAssetsAsync(ws, [], [], state, default);
        Assert.DoesNotContain(state.DraftDocument.Value.GetProperty("entities").EnumerateArray(), e => e.GetProperty("shape").GetString() == "Tree");
        await Assert.ThrowsAsync<JsonException>(() => new OllamaStage3DSpatialBlocker(factory).PlanBlockingAndActionsAsync(ws, [], state, default));
    }

    [Fact]
    public async Task LocalLlmSpecialists_StripQwenThinkBlocks_RecoverAliases_AndFillIncompletePromptCameraAndTransition()
    {
        var ws = await _memory.CreateAsync("Detective Office");
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("req_30b", "A detective enters an office", WorkspaceId: ws.Id, DurationSeconds: 9.0),
            Model = "qwen4:35b-a3b",
            StoryName = "Detective Office"
        };

        // Simulate a 30B local LLM (qwen4:35b-a3b / gemma4:31b) emitting <think> tags, ```json fences,
        // aliased keys (objects / actions / cameraShots), bare 1-character entity list, and unrequested Static camera
        var responses = new Queue<string>(
        [
            """
            {"message":{"content":"<think>Let me think about the office set...</think>\n```json\n{\"title\":\"Noir Office\",\"set\":{\"name\":\"Detective Office\",\"environmentType\":\"InteriorRoom\",\"width\":5.4,\"depth\":6.0,\"height\":3.1},\"objects\":[{\"id\":\"det_1\",\"name\":\"Detective\",\"type\":\"human\"}]}\n```"}}
            """,
            """
            {"message":{"content":"```json\n{\"actions\":[]}\n```"}}
            """,
            """
            {"message":{"content":"<think>Picking camera</think>{\"cameraShots\":[{\"startSec\":0,\"endSec\":9,\"shotSize\":\"MS\",\"movement\":\"Static\"}]}"}}
            """
        ]);
        var factory = new QueuedOllamaHttpClientFactory(responses);

        var architect = new OllamaStage3DSetArchitect(factory);
        var blocker = new OllamaStage3DSpatialBlocker(factory);
        var cinematographer = new OllamaStage3DCinematographer(factory);

        state.DraftDocument = await architect.DesignSetAndAssetsAsync(ws, [], [], state, CancellationToken.None);
        Assert.NotNull(state.CreativeBrief);
        Assert.True(state.CreativeBrief!.CameraPositionWasInferred);
        Assert.True(state.CreativeBrief.CameraTransitionWasInferred);
        Assert.True(state.CreativeBrief.SoundWasInferred);

        // Architect filled missing office openings & supporting furniture (Desk, Chair, Lamp, Laptop)
        Assert.True(state.DraftDocument.Value.GetProperty("set").GetProperty("openings").GetArrayLength() >= 2);
        var entitiesAfterArch = state.DraftDocument.Value.GetProperty("entities").EnumerateArray().ToArray();
        Assert.Contains(entitiesAfterArch, e => e.GetProperty("shape").GetString() == "Desk");
        Assert.Contains(entitiesAfterArch, e => e.GetProperty("shape").GetString() == "Mannequin");

        // Blocker filled multi-beat character choreography and relational OnSurface contacts
        state.DraftDocument = await blocker.PlanBlockingAndActionsAsync(ws, [], state, CancellationToken.None);
        var actionClips = state.DraftDocument.Value.GetProperty("actionClips").EnumerateArray().ToArray();
        Assert.True(actionClips.Length >= 2);

        // Cinematographer replaced unrequested single Static shot with Blend + SubjectTrack Follow
        state.DraftDocument = await cinematographer.PlanCinematographyAsync(ws, [], state, CancellationToken.None);
        var shots = state.DraftDocument.Value.GetProperty("shots").EnumerateArray().ToArray();
        Assert.Equal(2, shots.Length);
        Assert.Equal("SubjectTrack", shots[0].GetProperty("framingMode").GetString());
        Assert.Equal("Blend", shots[1].GetProperty("continuityIn").GetString());
        Assert.Equal("SubjectTrack", shots[1].GetProperty("framingMode").GetString());
    }

    [Fact]
    public async Task Cinematographer_NormalizesOppositeAzimuthCuts_ToBlendSubjectTrack()
    {
        var ws = await _memory.CreateAsync("Living Room");
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("req_jump", "Maya walks across the living room toward the window.", WorkspaceId: ws.Id, DurationSeconds: 12.0),
            Model = "qwen4:35b-a3b",
            StoryName = "Living Room",
            DraftDocument = JsonSerializer.SerializeToElement(new
            {
                title = "Living Room",
                durationSec = 12.0,
                entities = new[] { new { id = "maya", name = "Maya", kind = "Character", shape = "Mannequin" } },
                actionClips = new[] { new { entityId = "maya", startSec = 0, endSec = 10, action = "WalkTo" } },
                shots = Array.Empty<object>()
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        };

        var factory = new QueuedOllamaHttpClientFactory(new Queue<string>(
        [
            """
            {"message":{"content":"{\"shots\":[{\"id\":\"s1\",\"startSec\":0,\"endSec\":4,\"shotSize\":\"WS\",\"movement\":\"Static\",\"framingMode\":\"ArchitecturalLock\",\"azimuthOffsetDeg\":0,\"continuityIn\":\"Cut\",\"targetEntityId\":\"maya\"},{\"id\":\"s2\",\"startSec\":4,\"endSec\":8,\"shotSize\":\"MS\",\"movement\":\"DollyIn\",\"framingMode\":\"ScreenSpaceCompose\",\"azimuthOffsetDeg\":170,\"continuityIn\":\"Cut\",\"targetEntityId\":\"maya\"},{\"id\":\"s3\",\"startSec\":8,\"endSec\":12,\"shotSize\":\"CU\",\"movement\":\"Static\",\"framingMode\":\"ArchitecturalLock\",\"azimuthOffsetDeg\":-160,\"continuityIn\":\"Cut\",\"targetEntityId\":\"maya\"}]}"}}
            """
        ]));
        var cinematographer = new OllamaStage3DCinematographer(factory);
        state.DraftDocument = await cinematographer.PlanCinematographyAsync(ws, [], state, CancellationToken.None);
        var shots = state.DraftDocument.Value.GetProperty("shots").EnumerateArray().ToArray();
        Assert.Equal(3, shots.Length);
        Assert.Equal("Blend", shots[1].GetProperty("continuityIn").GetString());
        Assert.Equal("Blend", shots[2].GetProperty("continuityIn").GetString());
        Assert.All(shots, s => Assert.Equal("SubjectTrack", s.GetProperty("framingMode").GetString()));
        Assert.Equal("Follow", shots[0].GetProperty("movement").GetString());
        Assert.Equal("DollyIn", shots[1].GetProperty("movement").GetString());
        Assert.Equal("Follow", shots[2].GetProperty("movement").GetString());
        var az0 = shots[0].GetProperty("azimuthOffsetDeg").GetDouble();
        var az1 = shots[1].GetProperty("azimuthOffsetDeg").GetDouble();
        var az2 = shots[2].GetProperty("azimuthOffsetDeg").GetDouble();
        Assert.True(Math.Abs(az1 - az0) <= 42.1, $"az1={az1} az0={az0}");
        Assert.True(Math.Abs(az2 - az1) <= 42.1, $"az2={az2} az1={az1}");
    }

    [Fact]
    public async Task Cinematographer_PreservesRequestedDollyAndTruck_OnWalkingSubject()
    {
        var ws = await _memory.CreateAsync("Living Room");
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("req_dolly", "Maya walks across the living room. Dolly in, then truck right.", WorkspaceId: ws.Id, DurationSeconds: 8.0),
            Model = "qwen4:35b-a3b",
            StoryName = "Living Room",
            DraftDocument = JsonSerializer.SerializeToElement(new
            {
                title = "Living Room",
                durationSec = 8.0,
                entities = new[] { new { id = "maya", name = "Maya", kind = "Character", shape = "Mannequin" } },
                actionClips = new[] { new { entityId = "maya", startSec = 0, endSec = 8, action = "WalkTo" } },
                shots = Array.Empty<object>()
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        };

        var factory = new QueuedOllamaHttpClientFactory(new Queue<string>(
        [
            """
            {"message":{"content":"{\"shots\":[{\"id\":\"s1\",\"startSec\":0,\"endSec\":4,\"shotSize\":\"WS\",\"movement\":\"DollyIn\",\"framingMode\":\"ScreenSpaceCompose\",\"azimuthOffsetDeg\":20,\"continuityIn\":\"Cut\",\"targetEntityId\":\"maya\"},{\"id\":\"s2\",\"startSec\":4,\"endSec\":8,\"shotSize\":\"MS\",\"movement\":\"TruckRight\",\"framingMode\":\"ArchitecturalLock\",\"azimuthOffsetDeg\":28,\"continuityIn\":\"Cut\",\"targetEntityId\":\"maya\"}]}"}}
            """
        ]));
        var cinematographer = new OllamaStage3DCinematographer(factory);
        state.DraftDocument = await cinematographer.PlanCinematographyAsync(ws, [], state, CancellationToken.None);
        var shots = state.DraftDocument.Value.GetProperty("shots").EnumerateArray().ToArray();
        Assert.Equal(2, shots.Length);
        Assert.Equal("DollyIn", shots[0].GetProperty("movement").GetString());
        Assert.Equal("TruckRight", shots[1].GetProperty("movement").GetString());
        Assert.All(shots, s => Assert.Equal("SubjectTrack", s.GetProperty("framingMode").GetString()));
        Assert.Equal("Blend", shots[1].GetProperty("continuityIn").GetString());
    }

    [Fact]
    public async Task Cinematographer_LayoutRefWalking_UsesSubjectTrack()
    {
        var ws = await _memory.CreateAsync("Referenced Room");
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun(
                "req_layout_walk",
                "Maya walks toward the window.",
                WorkspaceId: ws.Id,
                DurationSeconds: 10.0,
                ReferenceImages: [new Stage3DReferenceImage("floorplan.jpg", "Layout")]),
            Model = "qwen4:35b-a3b",
            StoryName = "Referenced Room",
            DraftDocument = JsonSerializer.SerializeToElement(new
            {
                title = "Referenced Room",
                durationSec = 10.0,
                entities = new[] { new { id = "maya", name = "Maya", kind = "Character", shape = "Mannequin" } },
                actionClips = new[] { new { entityId = "maya", startSec = 0, endSec = 8, action = "WalkTo" } },
                shots = Array.Empty<object>()
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        };

        var cinematographer = new OllamaStage3DCinematographer(new QueuedOllamaHttpClientFactory(new Queue<string>(
        [
            """
            {"message":{"content":"{\"shots\":[{\"id\":\"s1\",\"startSec\":0,\"endSec\":10,\"shotSize\":\"WS\",\"movement\":\"Static\",\"framingMode\":\"ArchitecturalLock\",\"azimuthOffsetDeg\":0,\"targetEntityId\":\"maya\"}]}"}}
            """
        ])));
        state.DraftDocument = await cinematographer.PlanCinematographyAsync(ws, [], state, CancellationToken.None);
        var locked = state.DraftDocument.Value.GetProperty("shots").EnumerateArray().ToArray();
        Assert.Single(locked);
        Assert.Equal("SubjectTrack", locked[0].GetProperty("framingMode").GetString());

        // Fallback synthesizer (no usable LLM shots) must also SubjectTrack a walking layout-ref scene.
        var fallbackState = new SceneStage3DState
        {
            Input = state.Input,
            Model = state.Model,
            StoryName = state.StoryName,
            DraftDocument = state.DraftDocument
        };
        fallbackState.DraftDocument = JsonSerializer.SerializeToElement(new
        {
            title = "Referenced Room",
            durationSec = 10.0,
            entities = new[] { new { id = "maya", name = "Maya", kind = "Character", shape = "Mannequin" } },
            actionClips = new[] { new { entityId = "maya", startSec = 0, endSec = 8, action = "WalkTo" } },
            shots = Array.Empty<object>()
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var fallback = new OllamaStage3DCinematographer(new QueuedOllamaHttpClientFactory(new Queue<string>(
        [
            """{"message":{"content":"not-json"}}"""
        ])));
        fallbackState.DraftDocument = await fallback.PlanCinematographyAsync(ws, [], fallbackState, CancellationToken.None);
        var synthesized = fallbackState.DraftDocument.Value.GetProperty("shots").EnumerateArray().ToArray();
        Assert.True(synthesized.Length >= 1);
        Assert.All(synthesized, s => Assert.Equal("SubjectTrack", s.GetProperty("framingMode").GetString()));
        Assert.DoesNotContain(synthesized, s => s.GetProperty("framingMode").GetString() == "ArchitecturalLock");
    }

    [Fact]
    public async Task Cinematographer_ClampsSteepPitch_AndZAxisDolly()
    {
        var ws = await _memory.CreateAsync("Studio");
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("req_pitch", "Heroic close-up. Dolly in on Maya toward the projection wall.", WorkspaceId: ws.Id, DurationSeconds: 8.0),
            Model = "qwen4:35b-a3b",
            StoryName = "Studio",
            DraftDocument = JsonSerializer.SerializeToElement(new
            {
                title = "Studio",
                durationSec = 8.0,
                entities = new[] { new { id = "maya", name = "Maya", kind = "Character", shape = "Mannequin" } },
                actionClips = new[] { new { entityId = "maya", startSec = 0, endSec = 6, action = "WalkTo" } },
                shots = Array.Empty<object>()
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        };

        var factory = new QueuedOllamaHttpClientFactory(new Queue<string>(
        [
            """
            {"message":{"content":"{\"shots\":[{\"id\":\"s1\",\"startSec\":0,\"endSec\":4,\"shotSize\":\"WS\",\"angle\":\"EyeLevel\",\"movement\":\"DollyIn\",\"azimuthOffsetDeg\":90,\"pitchOffsetDeg\":8,\"heightOffsetMeters\":0.1,\"framingMode\":\"SubjectTrack\",\"targetEntityId\":\"maya\"},{\"id\":\"s2\",\"startSec\":4,\"endSec\":6,\"shotSize\":\"MCU\",\"angle\":\"HighAngle\",\"movement\":\"Follow\",\"pitchOffsetDeg\":70,\"heightOffsetMeters\":1.6,\"framingMode\":\"SubjectTrack\",\"continuityIn\":\"Cut\",\"targetEntityId\":\"maya\"},{\"id\":\"s3\",\"startSec\":6,\"endSec\":8,\"shotSize\":\"CU\",\"angle\":\"Overhead\",\"movement\":\"Follow\",\"pitchOffsetDeg\":78,\"heightOffsetMeters\":2.0,\"framingMode\":\"SubjectTrack\",\"continuityIn\":\"Cut\",\"targetEntityId\":\"maya\"}]}"}}
            """
        ]));
        var cinematographer = new OllamaStage3DCinematographer(factory);
        state.DraftDocument = await cinematographer.PlanCinematographyAsync(ws, [], state, CancellationToken.None);
        var shots = state.DraftDocument.Value.GetProperty("shots").EnumerateArray().ToArray();
        Assert.Equal(3, shots.Length);
        Assert.Equal("DollyIn", shots[0].GetProperty("movement").GetString());
        Assert.True(Math.Abs(shots[0].GetProperty("azimuthOffsetDeg").GetDouble()) <= 18.1);
        Assert.Equal("LowAngle", shots[2].GetProperty("angle").GetString());
        Assert.True(shots[1].GetProperty("pitchOffsetDeg").GetDouble() <= 16.1);
        Assert.True(shots[2].GetProperty("heightOffsetMeters").GetDouble() <= 0.36);
        Assert.Equal("Blend", shots[1].GetProperty("continuityIn").GetString());
    }

    [Fact]
    public async Task Blocker_PlacesProjectionWall_AgainstNorthWall()
    {
        var ws = await _memory.CreateAsync("Studio");
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("req_wall", "Maya walks toward the projection wall.", WorkspaceId: ws.Id, DurationSeconds: 8.0),
            Model = "qwen4:35b-a3b",
            StoryName = "Studio",
            DraftDocument = JsonSerializer.SerializeToElement(new
            {
                title = "Studio",
                durationSec = 8.0,
                set = new { name = "Studio", environmentType = "InteriorRoom", width = 12.0, depth = 10.0, height = 3.4 },
                entities = new object[]
                {
                    new { id = "maya", name = "Maya", kind = "Character", shape = "Mannequin" },
                    new { id = "desk_1", name = "Desk", kind = "Furniture", shape = "Desk" },
                    new { id = "wall_1", name = "Projection Wall", kind = "Prop", shape = "Screen" }
                },
                actionClips = Array.Empty<object>(),
                shots = Array.Empty<object>()
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        };

        var factory = new QueuedOllamaHttpClientFactory(new Queue<string>(
        [
            """
            {"message":{"content":"{\"entities\":[{\"id\":\"wall_1\",\"spatial\":{\"relation\":\"OnSurface\",\"anchorEntityId\":\"desk_1\"}}],\"actionClips\":[{\"entityId\":\"maya\",\"startSec\":0,\"endSec\":6,\"action\":\"WalkTo\"}]}"}}
            """
        ]));
        var blocker = new OllamaStage3DSpatialBlocker(factory);
        state.DraftDocument = await blocker.PlanBlockingAndActionsAsync(ws, [], state, CancellationToken.None);
        var wall = state.DraftDocument.Value.GetProperty("entities").EnumerateArray()
            .First(e => e.GetProperty("id").GetString() == "wall_1");
        Assert.Equal("AgainstWall", wall.GetProperty("spatial").GetProperty("relation").GetString());
        Assert.Equal("North", wall.GetProperty("spatial").GetProperty("wall").GetString());
    }

    [Fact]
    public void Stage3DVideoChoreographyCompiler_LocksRenderGuidance_ExtractsGroundedFoley_AndFlagsOppositeRenderedCameraMotion()
    {
        var bp = new SceneSetBlueprint(
            "ws_1", "loc_1", "Detective Office", "InteriorRoom", 5.4, 6.0, 3.1, "noir",
            [new SceneWallOpening("Window", "West", -0.3, 1.5, 1.4, 0.95)],
            [new SceneAnchoredFurniture("desk_1", "Writing Desk", "Desk", new(0, 0, -2.2), 0, new(1.4, 0.76, 0.75))],
            DateTimeOffset.UtcNow);

        var staging = new SceneShotStaging(
            "ws_1", "shot_stage_1", "stage_noir_1", 2, 10.0, 1, 95,
            [new SceneEntityShotTransform("det_1", "Detective", new(1.8, 0, 1.2), -1.57, new(0.1, 0, -1.3), 3.14, "standing", null, null, null, null)],
            [
                new SceneVerifiedCameraShot("s1", 0, 5.5, "WS", "EyeLevel", "TruckRight", "ScreenSpaceCompose", 28.0,
                    new(0, 1.5, 3.2), new(0, 1.2, -1.0), new(1.1, 1.5, 2.8), new(0, 1.2, -1.0), 2.0, -24.0, "det_1", "truck-right",
                    "Cut", null, "28mm eye-level WS (truck-right); Detective moves screen-right (u=0.72) to center-frame (u=0.48)."),
                new SceneVerifiedCameraShot("s2", 5.5, 10.0, "MCU", "EyeLevel", "DollyIn", "ScreenSpaceCompose", 50.0,
                    new(0.4, 1.5, 2.0), new(0.1, 1.3, -1.2), new(0.2, 1.5, 1.4), new(0.1, 1.3, -1.2), 1.0, -10.0, "det_1", "dolly-in",
                    "Blend", 1.3, "Smooth blend transition (1.3s) into 50mm eye-level MCU (dolly-in); Detective stays left-third (u=0.42).")
            ],
            null,
            "Verified noir office 3D animation",
            DateTimeOffset.UtcNow,
            ActionBeats: ["0.0s-5.5s: Detective approaches Writing Desk", "5.5s-10.0s: Detective inspects dossier"],
            SoundCues:
            [
                "0.0s-10.0s [dialogue_policy]: No spoken dialogue requested — keep character mouths closed.",
                "0.0s-5.5s [foley]: Natural paced footsteps from Detective",
                "5.8s-7.4s [foley]: Gentle solid placement of dossier onto Writing Desk"
            ]);

        var videoState = new AgctorSDK.Host.Services.VideoWorkflow.SceneVideoState
        {
            Input = new AgctorSDK.Host.Services.VideoWorkflow.StartSceneVideoRun(
                "req_vid", "ws_1", "A detective enters an office", TotalSeconds: 10, ClipSeconds: 5, Stage3DStageId: "stage_noir_1"),
            ExpectedSpeechLanguage = "none",
            VerifiedSetBlueprints = [bp],
            VerifiedShotStagings = [staging],
            Current = 0,
            Clips =
            [
                new AgctorSDK.Host.Services.VideoWorkflow.SceneVideoClip { ShotId = "c1", DurationSeconds = 5, Prompt = "Detective enters office." },
                new AgctorSDK.Host.Services.VideoWorkflow.SceneVideoClip { ShotId = "c2", DurationSeconds = 5, Prompt = "Detective inspects desk." }
            ]
        };

        // 1. Render guidance injects 3D PREVISUALIZATION CHOREOGRAPHY LOCK with layout, trajectory, and silent-mouth discipline
        var clip1Guidance = AgctorSDK.Host.Services.VideoWorkflow.SceneBoundaryGuidance.Instruction(videoState, videoState.Clips[0]);
        Assert.NotNull(clip1Guidance);
        Assert.Contains("3D PREVISUALIZATION CHOREOGRAPHY LOCK", clip1Guidance!);
        Assert.Contains("Detective Office", clip1Guidance);
        Assert.Contains("truck-right", clip1Guidance);
        Assert.Contains("No spoken dialogue", clip1Guidance);

        videoState.Current = 1;
        var clip2Guidance = AgctorSDK.Host.Services.VideoWorkflow.SceneBoundaryGuidance.Instruction(videoState, videoState.Clips[1]);
        Assert.Contains("Smooth blend transition (1.3s)", clip2Guidance!);

        // 2. Grounded 3D foley cues slice cleanly per clip (0.0-0.5s trailing footsteps + 0.8-2.4s dossier placement)
        var foleyClip2 = AgctorSDK.Host.Services.VideoWorkflow.Stage3DVideoChoreographyCompiler.ExtractGrounded3DFoleyCues(videoState, 1, 5);
        Assert.Equal(2, foleyClip2.Count);
        Assert.All(foleyClip2, c => Assert.Equal("action-hit", c.Kind));
        Assert.Contains(foleyClip2, c => c.Description.Contains("dossier", StringComparison.OrdinalIgnoreCase));

        // 3. Visual Critic 3D-vs-Video check passes matching camera motion and flags reversed camera motion!
        videoState.Current = 0;
        var matchingEvidence = new AgctorSDK.Host.Services.VideoWorkflow.SceneVideoEvidence(
            ["a", "b", "c"],
            OpeningCamera: new SceneCameraMotionEvidence("pan-right", 0.04, 0.0, 0.0, "moderate", 0.85, true));
        Assert.Null(AgctorSDK.Host.Services.VideoWorkflow.Stage3DVideoChoreographyCompiler.VerifyRenderedCameraAgainst3D(videoState, 0, matchingEvidence));

        var conflictingEvidence = new AgctorSDK.Host.Services.VideoWorkflow.SceneVideoEvidence(
            ["a", "b", "c"],
            OpeningCamera: new SceneCameraMotionEvidence("pan-left", -0.05, 0.0, 0.0, "moderate", 0.88, true));
        var mismatch = AgctorSDK.Host.Services.VideoWorkflow.Stage3DVideoChoreographyCompiler.VerifyRenderedCameraAgainst3D(videoState, 0, conflictingEvidence);
        Assert.NotNull(mismatch);
        Assert.Contains("truck-right", mismatch!);
        Assert.Contains("pan-left", mismatch);
    }

    [Fact]
    public async Task LongScriptIsSentOnceAndRetryResumesTheFailedArchitect()
    {
        var ws = await _memory.CreateAsync("Night");
        var script = "Shot 1: " + new string('x', 17000);
        var http = new PlannerHttp((call, _) => Task.FromResult(call == 1
            ? new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
                { Content = new StringContent("""{"error":"model does not support chat"}""") }
            : new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new StringContent(JsonSerializer.Serialize(new { message = new { content = """{"entities":[{"id":"robot","name":"Robot"}]}""" } })) }));
        var loop = CreateLoop(new FakeCynelo3DClient(), new ScriptedVisionCritic([]),
            architect: new OllamaStage3DSetArchitect(http));
        var run = await CreateQueuedStage3DRunAsync(ws.Id, "slow-set", script);
        async Task Tick() => await loop.StepAsync((await _runs.ClaimAsync(TimeSpan.FromSeconds(30)))!, default);
        await Tick();
        await Tick();
        var paused = (await _runs.GetAsync(run.Id))!;
        Assert.Equal("waiting", paused.Status);
        Assert.Contains("HTTP 400: model does not support chat", paused.Question!.Prompt);
        Assert.DoesNotContain("Cynelo3D", paused.Question.Prompt);
        Assert.Equal("Retry architect", Assert.Single(paused.Question.Choices).Label);
        var payload = Assert.Single(http.Requests).GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Equal(2, payload.Split(script).Length);
        Assert.Equal(script, SceneStage3DLoop.State(paused).CreativeBrief!.StoryIntention);
        Assert.InRange(Stage3DOllamaHelper.PlanningSeconds(payload.Length, 0), 420, 480);
        await _runs.ReplyAsync(run.Id, paused.Revision, new AgentReply(paused.Question.Id, "guide", ""));
        await Tick();
        Assert.Equal("architect", (await _runs.GetAsync(run.Id))!.Phase);
        await Tick();
        var resumed = (await _runs.GetAsync(run.Id))!;
        Assert.Equal("blocking", resumed.Phase);
        Assert.Equal(2, http.Requests.Count);
        var state = SceneStage3DLoop.State(resumed);
        Assert.False(Stage3DOllamaHelper.DraftForRequest(state)!.ContainsKey("originalPrompt"));
        Assert.Equal(script, state.DraftDocument!.Value.GetProperty("originalPrompt").GetString());
    }

    [Fact]
    public async Task PlanningDeadlineIsDistinctFromUserCancellation()
    {
        var http = new PlannerHttp(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        });
        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            Stage3DOllamaHelper.ChatJsonAsync(http, "slow-model", "system", "input", null, default, timeoutSeconds: 1));
        Assert.Contains("slow-model", error.Message);
        Assert.Contains("1 seconds", error.Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Stage3DOllamaHelper.ChatJsonAsync(http, "slow-model", "system", "input", null, new CancellationToken(true)));
    }

    [Fact]
    public async Task ExplicitThinkingRejectionRetriesOnceWithoutChangingModelOrPrompt()
    {
        var http = new PlannerHttp((_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"error":"model does not support thinking"}""")
        }));
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            Stage3DOllamaHelper.ChatJsonAsync(http, "small", "system", "script", null, default));
        Assert.Equal(2, http.Requests.Count);
        Assert.False(http.Requests[0].GetProperty("think").GetBoolean());
        Assert.False(http.Requests[1].TryGetProperty("think", out _));
        Assert.All(http.Requests, r => Assert.Equal("small", r.GetProperty("model").GetString()));
        Assert.Equal(http.Requests[0].GetProperty("messages").GetRawText(), http.Requests[1].GetProperty("messages").GetRawText());
    }

    [Fact]
    public async Task LongPerformanceKeepsBirdRigAndDialogueOutsideSilentShot()
    {
        var workspace = await _memory.CreateAsync("A duet");
        const string prompt = "Shot 1 (0-10s) <d>Hello</d> Shot 2 (10-20s) NO SPEECH. A bird lands.";
        var state = new SceneStage3DState
        {
            Input = new StartStage3DRun("duet", prompt, WorkspaceId: workspace.Id, DurationSeconds: 60),
            Model = "test", StoryName = "A duet"
        };
        var http = new PlannerHttp((i, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { message = new { content = i == 1
                ? """{"entities":[{"id":"chick","kind":"Bird","name":"Chick","shape":"Kitbash"},{"id":"bot","kind":"Character","name":"Robot","shape":"Mannequin","asset":{"kitbashParts":[{"name":"head"}]}}]}"""
                : """{"actionClips":[{"entityId":"chick","startSec":10,"endSec":12,"action":"FlyTo"}]}""" } })
        }));
        state.DraftDocument = await new OllamaStage3DSetArchitect(http).DesignSetAndAssetsAsync(workspace, [], [], state, default);
        var entities = state.DraftDocument.Value.GetProperty("entities");
        Assert.Equal("Bird", entities[0].GetProperty("shape").GetString());
        Assert.Equal("Kitbash", entities[1].GetProperty("shape").GetString());
        Assert.StartsWith("dialogue_present", state.CreativeBrief!.SoundAndDialoguePolicy);
        await new OllamaStage3DSpatialBlocker(http).PlanBlockingAndActionsAsync(workspace, [], state, default);
        Assert.Equal(8192, http.Requests.Last().GetProperty("options").GetProperty("num_predict").GetInt32());
        Assert.False(Stage3DOllamaHelper.HasExplicitSpeechRequest("NO SPEECH."));
    }

    private sealed class PlannerHttp(Func<int, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler, IHttpClientFactory
    {
        public List<JsonElement> Requests { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct)));
            return await respond(Requests.Count, ct);
        }
    }

    private sealed class QueuedOllamaHttpClientFactory(Queue<string> responses) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new QueuedHandler(responses)) { BaseAddress = new Uri("http://127.0.0.1:11434/") };

        private sealed class QueuedHandler(Queue<string> q) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var body = q.Count > 0 ? q.Dequeue() : "{\"message\":{\"content\":\"{}\"}}";
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
                });
            }
        }
    }

    private SceneStage3DLoop CreateLoop(
        ICynelo3DClient cynelo3d,
        ScriptedVisionCritic critic,
        IStage3DCinematographer? cinematographer = null,
        IStage3DSpatialBlocker? blocker = null,
        ILogger<SceneStage3DLoop>? logger = null,
        IStage3DSetArchitect? architect = null)
    {
        var opts = new StaticOptionsMonitor<Stage3DOptions>(new Stage3DOptions { MaxAutoIterations = 3, RequestVisualSnapshots = false });
        return new SceneStage3DLoop(
            _runs,
            _memory,
            architect ?? new StubArchitect(),
            blocker ?? new StubBlocker(),
            cinematographer ?? new StubCinematographer(),
            cynelo3d,
            critic,
            opts,
            logger ?? NullLogger<SceneStage3DLoop>.Instance,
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

    private sealed class RecordingBlocker : IStage3DSpatialBlocker
    {
        public List<IReadOnlyList<Stage3DRepairFinding>> Orders { get; } = [];

        public Task<JsonElement> PlanBlockingAndActionsAsync(SceneWorkspace w, IReadOnlyList<SceneShotStaging> p, SceneStage3DState s, CancellationToken ct)
        {
            if (s.PendingRepairs.Count > 0)
                Orders.Add(s.PendingRepairs.ToList());
            return Task.FromResult(s.DraftDocument ?? JsonSerializer.SerializeToElement(new { }, WebJson));
        }
    }

    private sealed class RecordingCinematographer : IStage3DCinematographer
    {
        public List<IReadOnlyList<Stage3DRepairFinding>> Orders { get; } = [];
        private readonly StubCinematographer _inner = new();

        public Task<JsonElement> PlanCinematographyAsync(SceneWorkspace w, IReadOnlyList<SceneShotStaging> p, SceneStage3DState s, CancellationToken ct)
        {
            if (s.PendingRepairs.Count > 0)
                Orders.Add(s.PendingRepairs.ToList());
            return _inner.PlanCinematographyAsync(w, p, s, ct);
        }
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

    private sealed class ThrowingHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            throw new HttpRequestException("Ollama unreachable in test.");
    }

    private sealed class ThrowingCynelo3DClient(Exception ex) : ICynelo3DClient
    {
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
            CancellationToken ct) =>
            Task.FromException<Cynelo3DCompileOutcome>(ex);

        public Task<Cynelo3DDiagnosticBundle> GetDiagnosticsAsync(string stageId, bool includeSnapshots, string? baseUrlOverride, CancellationToken ct) =>
            Task.FromException<Cynelo3DDiagnosticBundle>(ex);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, Exception? Exception, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, exception, formatter(state, exception)));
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
                entities = new object?[]
                {
                    null,
                    new { entityId = "mug_1", endPosition = new { x = (double?)null, y = 0.78, z = -1.8 }, contactState = "on_surface:table_1" }
                },
                shots = new object[]
                {
                    new
                    {
                        shotId = (string?)null,
                        startSec = 0.0,
                        endSec = 10.0,
                        shotSize = (string?)null,
                        angle = (string?)null,
                        movement = "DollyIn",
                        framingMode = "ArchitecturalLock",
                        targetEntityId = "maya",
                        measuredMotionDirection = (string?)null,
                        // 30s timeline specialists write JSON null on the first shot's blend window.
                        transitionDurationSec = (double?)null,
                        samples = new object?[]
                        {
                            null,
                            new { label = "opening", lensMm = 28.0, pitchDeg = 2.0, azimuthDeg = 0.0, cameraPosition = (object?)null, cameraLookAt = new { x = (double?)null, y = 1.2, z = -1.0 } }
                        }
                    },
                    new
                    {
                        shotId = "shot_2",
                        startSec = 10.0,
                        endSec = 20.0,
                        shotSize = "MS",
                        angle = "EyeLevel",
                        movement = "Follow",
                        framingMode = "SubjectTrack",
                        targetEntityId = "maya",
                        measuredMotionDirection = "follow",
                        transitionDurationSec = 1.4,
                        samples = new object[]
                        {
                            new { label = "mid", lensMm = (double?)null, pitchDeg = (double?)null, azimuthDeg = (double?)null, cameraPosition = new { x = 0.0, y = 1.4, z = 1.6 }, cameraLookAt = new { x = 0.0, y = 1.2, z = -1.0 } }
                        }
                    },
                    new
                    {
                        shotId = "shot_3",
                        startSec = (double?)null,
                        endSec = 30.0,
                        shotSize = "MCU",
                        angle = "EyeLevel",
                        movement = "Follow",
                        framingMode = "SubjectTrack",
                        targetEntityId = "maya",
                        measuredMotionDirection = "follow",
                        transitionDurationSec = 1.4,
                        samples = new object[]
                        {
                            new { label = "close", lensMm = 50.0, pitchDeg = 4.0, azimuthDeg = -12.0, cameraPosition = new { x = 0.2, y = 1.3, z = 1.1 }, cameraLookAt = new { x = 0.0, y = 1.2, z = -1.0 } }
                        }
                    }
                },
                issues = Array.Empty<object>()
            }, WebJson);

            var returned = JsonNode.Parse(document.GetRawText()) as JsonObject ?? new JsonObject();
            // Agent compile can echo durationSec: null; commit must default instead of GetDouble on Null.
            returned["durationSec"] = null;
            returned["title"] = null;
            returned["actionClips"] = JsonNode.Parse("""[{"entityId":"maya","startSec":null,"endSec":2,"action":null}]""");
            if (returned["set"] is JsonObject setObj)
            {
                setObj["name"] = null;
                setObj["atmosphere"] = null;
            }
            if (returned["entities"] is JsonArray ents && ents.Count > 0 && ents[0] is JsonObject firstEnt)
            {
                firstEnt["kind"] = null;
                firstEnt["name"] = null;
                firstEnt["scale"] = JsonNode.Parse("""{"x":null,"y":1.75,"z":null}""");
            }
            var returnedDoc = JsonSerializer.Deserialize<JsonElement>(returned.ToJsonString(), WebJson);

            return Task.FromResult(new Cynelo3DCompileOutcome(
                id,
                CompileCalls,
                $"/api/stages/{id}/model.glb?rev={CompileCalls}",
                returnedDoc,
                JsonSerializer.SerializeToElement(new { durationSec = 8.0 }, WebJson),
                diag));
        }

        public Task<Cynelo3DDiagnosticBundle> GetDiagnosticsAsync(string stageId, bool includeSnapshots, string? baseUrlOverride, CancellationToken ct)
        {
            // Critic overwrites LatestDiagnostics; commit reads this payload, not the compile body.
            var diag = JsonSerializer.SerializeToElement(new
            {
                qualityScore = 92,
                shots = new object[]
                {
                    new { shotId = (string?)null, startSec = 0.0, endSec = 10.0, shotSize = (string?)null, transitionDurationSec = (double?)null, samples = new object?[] { null, new { lensMm = 28.0, pitchDeg = 2.0, azimuthDeg = 0.0, cameraPosition = (object?)null, cameraLookAt = new { x = (double?)null, y = 1.2, z = -1.0 } } } },
                    new { shotId = "shot_2", startSec = 10.0, endSec = 20.0, transitionDurationSec = 1.4, samples = new object[] { new { lensMm = (double?)null, pitchDeg = (double?)null, azimuthDeg = (double?)null, cameraPosition = new { x = 0.0, y = 1.4, z = 1.6 }, cameraLookAt = new { x = 0.0, y = 1.2, z = -1.0 } } } },
                    new { shotId = "shot_3", startSec = (double?)null, endSec = 30.0, transitionDurationSec = 1.4, samples = new object[] { new { lensMm = 50.0, pitchDeg = 4.0, azimuthDeg = -12.0, cameraPosition = new { x = 0.2, y = 1.3, z = 1.1 }, cameraLookAt = new { x = 0.0, y = 1.2, z = -1.0 } } } }
                },
                issues = Array.Empty<object>()
            }, WebJson);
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
