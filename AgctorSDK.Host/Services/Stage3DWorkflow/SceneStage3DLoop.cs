using System.Text.Json;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Utils;
using AgctorSDK.Core.Workflows;
using Microsoft.Extensions.Options;

namespace AgctorSDK.Host.Services.Stage3DWorkflow;

/// <summary>
/// Autonomous 3D Stage multi-agent orchestration loop (scene-stage-3d).
/// Coordinates Set &amp; Asset Architect, Spatial Blocking agent, Cinematographer, Stage Render agent,
/// Dual-View 3D Vision critic, and Scene Memory agent under 3D Director. Camera/wall critic
/// findings become typed repair orders (self-heal) instead of escalating after a few weak attempts.
/// </summary>
public sealed class SceneStage3DLoop(
    IAgentRunStore runs,
    ISceneMemoryStore memory,
    IStage3DSetArchitect architect,
    IStage3DSpatialBlocker blocker,
    IStage3DCinematographer cinematographer,
    ICynelo3DClient cynelo3d,
    IStage3DVisionCritic critic,
    IOptionsMonitor<Stage3DOptions> options,
    ILogger<SceneStage3DLoop> log,
    IGraphBridge? graphBridge = null)
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static readonly AgentChoice[] InterventionChoices =
    [
        new("continue", "Resume automatic 3D refinement", Recommended: true),
        new("accept_current", "Accept current 3D scene as-is"),
        new("accept_best", "Use highest-scoring attempt so far")
    ];

    public static string Role(AgentRun run) => SceneStage3DRoles.Owner(run);

    public static SceneStage3DState State(AgentRun run) =>
        run.State.Deserialize<SceneStage3DState>(WebJson) ?? new SceneStage3DState();

    private static string DescribeStep(string phase, int attempt, int maxAttempts) => phase switch
    {
        "initialize" => "Hydrate Scene Memory workspace and spatial blueprints.",
        "architect" => $"Design room architecture and Tier 1 3D assets (Attempt {attempt}/{maxAttempts}).",
        "blocking" => $"Solve relational object placement and character choreography (Attempt {attempt}/{maxAttempts}).",
        "cinematography" => $"Compose 6-DOF camera angles, lens, and movement (Attempt {attempt}/{maxAttempts}).",
        "compile" => $"Compile animated .glb and compute frustum/contact telemetry (Attempt {attempt}/{maxAttempts}).",
        "critic" => $"Inspect Dual-View renders and frustum telemetry against prompt & references (Attempt {attempt}/{maxAttempts}).",
        "triage" => $"Evaluate 3D Vision Critic report and decide next move (Attempt {attempt}/{maxAttempts}).",
        "commit" => "Commit verified 3D set blueprint and shot staging to Scene Memory.",
        _ => "Continue 3D stage orchestration."
    };

    public async Task StepAsync(AgentRunLease lease, CancellationToken ct)
    {
        var run = lease.Run;
        var state = State(run);
        if (string.IsNullOrWhiteSpace(state.Input.Model))
        {
            var liveDefault = AgctorSDK.Core.Ollama.OllamaRuntimeConfiguration.GetDefaultModel();
            if (!string.IsNullOrWhiteSpace(liveDefault))
                state.Model = liveDefault;
        }
        state.MaxAutoIterations = Math.Clamp(state.MaxAutoIterations <= 0 ? 3 : state.MaxAutoIterations, 1, 3);
        var role = Role(run);

        if (run.Status == "waiting" && run.Reply == null)
            return;

        // 1. Check out-of-band Intervene request BEFORE advancing to the next specialist!
        if (run.Reply == null)
        {
            var intervention = await runs.ConsumeInterventionAsync(run.Id, ct);
            if (intervention != null)
            {
                if (!string.IsNullOrWhiteSpace(intervention.Note))
                    state.GuidanceNote = AppendGuidance(state.GuidanceNote, intervention.Note);

                var stageNote = state.CurrentStageId != null
                    ? $"Paused at Attempt {state.Attempt}/{state.DisplayAttemptLimit} (Stage {state.CurrentStageId} rev {state.CurrentRevision}). "
                    : $"Paused at Attempt {state.Attempt}/{state.DisplayAttemptLimit}. ";
                var prompt = stageNote + "Add 3D viewport annotations or type guidance for the 3D Director, or resume/accept below.";
                Ask(run, "stage3d-intervene", prompt, BuildChoices(state, isEscalation: false), "user_intervened");
                run.State = JsonSerializer.SerializeToElement(state, WebJson);
                await runs.SaveAsync(lease, SceneStage3DRoles.Director, "waiting", prompt, ct);
                return;
            }
        }

        // 2. Consume any incoming Inter-Graph envelopes from Video Director
        if (graphBridge != null)
        {
            var inbox = await graphBridge.ConsumeInboxAsync(run.Id, ct);
            foreach (var env in inbox)
            {
                run.PeerRunId ??= env.FromRunId;
                run.PeerScenarioId ??= env.FromScenarioId;
                if (!string.IsNullOrWhiteSpace(env.Summary))
                    state.GuidanceNote = AppendGuidance(state.GuidanceNote, $"[From {env.FromDirector}]: {env.Summary}");
            }
        }

        run.Status = "running";
        run.DueAt = DateTimeOffset.UtcNow;
        var dispatchedPhase = run.Phase;
        var exchangeId = Guid.NewGuid().ToString("N");

        await runs.ActivityAsync(lease, SceneStage3DRoles.Director,
            $"Routing to {role}: {DescribeStep(run.Phase, state.Attempt, state.DisplayAttemptLimit)}", ct,
            role == SceneStage3DRoles.Director
                ? null
                : new(SceneStage3DRoles.Director, role, dispatchedPhase, exchangeId,
                    Operation: DescribeStep(run.Phase, state.Attempt, state.DisplayAttemptLimit), Outcome: "started"));

        string summary;
        try
        {
            if (run.Reply != null)
            {
                state.RecentPhaseKeys.Clear();
                state.LastFailureSignature = null;
                state.RepeatedFailureCount = 0;
                summary = await ResumeFromHumanAsync(run, state, ct);
            }
            else
            {
                summary = await AdvanceAsync(lease, run, state, ct);
            }
            run.Failures = 0;
            state.LastFailureSignature = null;
            state.RepeatedFailureCount = 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            var detail = Stage3DStepFailure.Flatten(ex);
            log.LogError(ex, "3D Stage run {RunId} failed during {Phase}: {Detail}", run.Id, run.Phase, detail);
            run.Failures++;
            var sig = $"{run.Phase}:{ex.GetType().Name}:{ex.Message}";
            if (string.Equals(state.LastFailureSignature, sig, StringComparison.Ordinal))
                state.RepeatedFailureCount++;
            else
            {
                state.LastFailureSignature = sig;
                state.RepeatedFailureCount = 1;
            }

            bool deterministicRepeat = ex is ArgumentException or JsonException or NotSupportedException && state.RepeatedFailureCount >= 2;
            summary = Stage3DStepFailure.DirectorPrompt(ex, run.Failures, run.Phase);

            var planner = run.Phase is "architect" or "blocking" or "cinematography" or "critic";
            var needsAttention = planner && (ex is TimeoutException ||
                ex is HttpRequestException { StatusCode: { } status } && (int)status is >= 400 and < 500 and not (408 or 429));
            if (needsAttention || deterministicRepeat || run.Failures >= 3)
            {
                var choices = BuildChoices(state, isEscalation: true);
                if (planner)
                    choices = choices.Select(c => c.Id == "guide" ? c with { Label = $"Retry {run.Phase}" } : c).ToArray();
                Ask(run, "retry", planner ? summary : summary + " Check that Cynelo3D is running and retry, or adjust your instructions.",
                    choices, deterministicRepeat ? "repeated_error" : "step_failed");
            }
            else
            {
                run.DueAt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(15, Math.Pow(2, run.Failures)));
            }
        }

        run.State = JsonSerializer.SerializeToElement(state, WebJson);
        await runs.SaveAsync(lease, role, run.Status,
            run.Status == "waiting" ? run.Question?.Prompt ?? summary : summary, ct,
            role == SceneStage3DRoles.Director
                ? null
                : new(role, SceneStage3DRoles.Director, dispatchedPhase, exchangeId, Outcome: "completed"));
    }

    private async Task<string> AdvanceAsync(AgentRunLease lease, AgentRun run, SceneStage3DState state, CancellationToken ct)
    {
        run.Steps++;
        if (run.Steps > 96)
        {
            Ask(run, "stage3d-escalation", "Paused after reaching the 3D step safety cap.", BuildChoices(state, isEscalation: true), "step_limit");
            return run.Question!.Prompt;
        }

        if (DetectPhaseLoop(state, run.Phase) is { } loopReason)
        {
            log.LogWarning("3D Stage run {RunId} broke out of phase loop at {Phase}: {Reason}", run.Id, run.Phase, loopReason);
            Ask(run, "stage3d-escalation", $"Paused automatic 3D loop ({loopReason}) to prevent cycling.", BuildChoices(state, isEscalation: true), "loop_detected");
            return run.Question!.Prompt;
        }

        switch (run.Phase)
        {
            case "initialize":
            {
                SceneWorkspace workspace;
                if (string.IsNullOrWhiteSpace(run.WorkspaceId) || run.WorkspaceId.StartsWith("pending-", StringComparison.Ordinal))
                {
                    await ToolTraceAsync(lease, SceneStage3DRoles.Memory, "Scene Memory", "memory", "initialize", "Create Scene Memory workspace", async () =>
                    {
                        workspace = !string.IsNullOrWhiteSpace(state.Input.ProjectId) && !string.IsNullOrWhiteSpace(state.Input.StoryId)
                            ? await memory.ConnectAsync(state.StoryName, new("cynelo", state.Input.ProjectId!, state.Input.StoryId!), null, ct)
                            : await memory.CreateAsync(state.StoryName, ct);
                        run.WorkspaceId = workspace.Id;
                        state.StoryId ??= workspace.Connection?.StoryId;
                    }, ct);
                }
                else
                {
                    workspace = await memory.GetAsync(run.WorkspaceId, ct);
                }

                // If revising an existing 3D stage, load its current StageDocument as starting draft!
                if (!string.IsNullOrWhiteSpace(state.Input.ExistingStageId) && state.DraftDocument == null)
                {
                    var existing = await cynelo3d.GetStageAsync(state.Input.ExistingStageId!, state.Input.Cynelo3DUrl, ct);
                    if (existing is { ValueKind: JsonValueKind.Object } exObj && exObj.TryGetProperty("document", out var docEl))
                    {
                        state.CurrentStageId = state.Input.ExistingStageId;
                        state.CurrentRevision = JsonElementNumbers.ReadInt(exObj, "revision", 1);
                        state.DraftDocument = docEl.Clone();
                    }
                }

                run.Phase = "architect";
                return "Scene Memory workspace ready for 3D staging.";
            }

            case "architect":
            {
                var workspace = await memory.GetAsync(run.WorkspaceId, ct);
                var blueprints = await memory.ReadSetBlueprintsAsync(run.WorkspaceId, cancellationToken: ct);
                var profiles = await memory.ReadEntitySpatialProfilesAsync(run.WorkspaceId, cancellationToken: ct);

                await ToolTraceAsync(lease, SceneStage3DRoles.Architect, "Ollama", "llm", "architect", "Design room set & Tier 1 3D assets", async () =>
                {
                    state.DraftDocument = await architect.DesignSetAndAssetsAsync(workspace, blueprints, profiles, state, ct);
                    state.DraftDocument = Stage3DOllamaHelper.StampResolvedDuration(state);
                }, ct);

                // If this was a targeted Attempt 2/3 architect fix and blocking/shots already exist, still re-verify blocking -> compile
                run.Phase = "blocking";
                return $"Set & Asset Architect prepared 3D set and entities (Attempt {state.Attempt}/{state.DisplayAttemptLimit}).";
            }

            case "blocking":
            {
                var workspace = await memory.GetAsync(run.WorkspaceId, ct);
                var stagings = await memory.ReadShotStagingsAsync(run.WorkspaceId, cancellationToken: ct);

                await ToolTraceAsync(lease, SceneStage3DRoles.Blocking, "Ollama", "llm", "blocking", "Solve relational placement & actor paths", async () =>
                {
                    state.DraftDocument = await blocker.PlanBlockingAndActionsAsync(workspace, stagings, state, ct);
                    state.DraftDocument = Stage3DOllamaHelper.StampResolvedDuration(state);
                }, ct);

                // On Attempt 2/3 targeted blocking patch where shots already exist and cinematography wasn't targeted, go straight to compile!
                bool hasShots = state.DraftDocument is { ValueKind: JsonValueKind.Object } d &&
                                d.TryGetProperty("shots", out var s) && s.ValueKind == JsonValueKind.Array && s.GetArrayLength() > 0;
                run.Phase = (state.Attempt > 1 && hasShots && state.PendingTargetAgent == SceneStage3DRoles.Blocking)
                    ? "compile"
                    : "cinematography";
                return $"Spatial Blocking agent placed props/furniture and actor choreography (Attempt {state.Attempt}/{state.DisplayAttemptLimit}).";
            }

            case "cinematography":
            {
                var workspace = await memory.GetAsync(run.WorkspaceId, ct);
                var stagings = await memory.ReadShotStagingsAsync(run.WorkspaceId, cancellationToken: ct);

                await ToolTraceAsync(lease, SceneStage3DRoles.Cinematographer, "Ollama", "llm", "cinematography", "Compose 6-DOF camera shots & movement", async () =>
                {
                    state.DraftDocument = await cinematographer.PlanCinematographyAsync(workspace, stagings, state, ct);
                    state.DraftDocument = Stage3DOllamaHelper.StampResolvedDuration(state);
                }, ct);

                run.Phase = "compile";
                return $"Cinematographer configured 6-DOF camera trajectory (Attempt {state.Attempt}/{state.DisplayAttemptLimit}).";
            }

            case "compile":
            {
                var workspace = await memory.GetAsync(run.WorkspaceId, ct);
                var seed = BuildCynelo3DSeed(workspace);
                Cynelo3DCompileOutcome compiled = null!;

                await ToolTraceAsync(lease, SceneStage3DRoles.Render, "Cynelo3D Stage Compiler", "tool", "compile",
                    $"Compile .glb & frustum telemetry (Attempt {state.Attempt}/{state.DisplayAttemptLimit})", async () =>
                {
                    compiled = await cynelo3d.CompileAsync(
                        state.CurrentStageId,
                        state.DraftDocument!.Value,
                        seed,
                        state.Attempt == 1 ? state.Input.ReferenceImages : null,
                        $"AGCTOR 3D Agents · Attempt {state.Attempt}/{state.DisplayAttemptLimit}",
                        $"Attempt {state.Attempt}/{state.DisplayAttemptLimit}: Compiling 3D stage (.glb)...",
                        state.Input.Cynelo3DUrl,
                        ct);
                }, ct);

                state.CurrentStageId = compiled.StageId;
                state.CurrentRevision = compiled.Revision;
                state.CurrentGlbUrl = compiled.GlbUrl;
                state.DraftDocument = compiled.Document;
                state.LatestDiagnostics = compiled.Diagnostics;

                run.Phase = "critic";
                return $"Compiled 3D Stage {compiled.StageId} (rev {compiled.Revision}) — sending to 3D Vision critic.";
            }

            case "critic":
            {
                Cynelo3DDiagnosticBundle bundle = null!;
                await ToolTraceAsync(lease, SceneStage3DRoles.VisionCritic, "3D Multi-View Snapshotter", "tool", "critic",
                    "Capture Dual-View blueprint, shot frames & frustum telemetry", async () =>
                {
                    bundle = await cynelo3d.GetDiagnosticsAsync(
                        state.CurrentStageId!,
                        options.CurrentValue.RequestVisualSnapshots,
                        state.Input.Cynelo3DUrl,
                        ct);
                }, ct);

                Stage3DCritiqueReport report = null!;
                await ToolTraceAsync(lease, SceneStage3DRoles.VisionCritic, "Ollama", "llm", "critic",
                    "Inspect 3D placement, surface contacts & camera angle", async () =>
                {
                    report = await critic.EvaluateAsync(state, bundle, ct);
                }, ct);

                state.LatestDiagnostics = bundle.Diagnostics;
                state.LatestCritique = report;
                state.Attempts.Add(new Stage3DAttemptRecord(
                    state.Attempt,
                    state.CurrentStageId!,
                    state.CurrentRevision,
                    report.Score,
                    report.Passed,
                    report.TargetAgent,
                    report.Issues,
                    report.Summary,
                    DateTimeOffset.UtcNow));

                if (state.BestCandidate == null || report.Score >= state.BestCandidate.Score)
                {
                    state.BestCandidate = new Stage3DBestCandidate(
                        state.Attempt,
                        state.CurrentStageId!,
                        state.CurrentRevision,
                        report.Score,
                        report.Summary,
                        state.DraftDocument!.Value.Clone());
                }

                run.Phase = "triage";
                return report.Passed
                    ? $"3D Vision critic approved Attempt {state.Attempt}/{state.DisplayAttemptLimit} (score {report.Score}/100): {report.Summary}"
                    : $"3D Vision critic flagged {report.Issues.Count} item(s) on Attempt {state.Attempt}/{state.DisplayAttemptLimit} (score {report.Score}/100) for {report.TargetAgent}.";
            }

            case "triage":
            {
                var critique = state.LatestCritique;
                if (critique == null || critique.Passed)
                {
                    state.CanIntervene = false;
                    run.Phase = "commit";
                    return "3D Director approved the verified 3D stage. Committing spatial truth to Scene Memory.";
                }

                // Enable the non-blocking [Intervene] UI button as soon as Attempt 1 needs refinement!
                state.CanIntervene = true;

                var findings = critique.Findings is { Count: > 0 } listed
                    ? listed
                    : Stage3DDirectorRepairRouter.InferFromProse(critique.Issues, critique.ConcreteFixes, critique.TargetAgent);
                var plan = Stage3DDirectorRepairRouter.Plan(
                    findings,
                    critique.TargetAgent,
                    state.Attempt,
                    state.MaxAutoIterations,
                    state.SelfHealPasses,
                    state.LastRepairSignature,
                    state.PendingTargetAgent);

                if (plan.Action == Stage3DDirectorRepairRouter.Escalate)
                {
                    var explanation = await critic.ExplainThreeAttemptFailureAsync(state, ct);
                    state.FailureExplanation = explanation;
                    Ask(run, "stage3d-escalation", explanation, BuildChoices(state, isEscalation: true), "max_attempts_reached");
                    return explanation;
                }

                state.PendingRepairs = plan.Repairs.ToList();
                state.LastRepairSignature = plan.Signature;
                state.PendingTargetAgent = plan.TargetAgent;
                if (plan.Action == Stage3DDirectorRepairRouter.SelfHeal)
                    state.SelfHealPasses++;
                state.Attempt++;
                run.Phase = plan.Phase;

                if (plan.Phase == "cinematography" && Stage3DTransitionRepair.TryApply(state))
                {
                    run.Phase = "compile";
                    return $"Attempt {state.Attempt}/{state.DisplayAttemptLimit} · Rechecking framing after replacing failed camera blends with cuts.";
                }

                var order = $"3D Director repair order → {plan.TargetAgent}: {plan.Guidance}";
                state.GuidanceNote = AppendGuidance(state.GuidanceNote, order);
                if (critique.ConcreteFixes.Count > 0)
                    state.GuidanceNote = AppendGuidance(state.GuidanceNote, string.Join(" ", critique.ConcreteFixes.Take(3)));

                var repairExchange = Guid.NewGuid().ToString("N");
                await runs.ActivityAsync(lease, SceneStage3DRoles.Director, order, ct,
                    new(SceneStage3DRoles.Director, plan.TargetAgent, "triage", repairExchange,
                        Operation: "repair-order", Outcome: "dispatched"));

                var leadIssue = critique.Issues.FirstOrDefault() ?? critique.Summary;
                var healNote = plan.Action == Stage3DDirectorRepairRouter.SelfHeal ? " (self-heal)" : "";
                return $"Attempt {state.Attempt}/{state.DisplayAttemptLimit}{healNote} · Routing repair to {plan.TargetAgent}: {leadIssue}";
            }

            case "commit":
            {
                await ToolTraceAsync(lease, SceneStage3DRoles.Memory, "Scene Memory", "memory", "commit",
                    "Commit verified 3D set blueprint, spatial profiles & shot staging", async () =>
                {
                    await CommitSpatialTruthToSceneMemoryAsync(run, state, ct);
                }, ct);

                // Notify linked Video Director over IGraphBridge if a peer video run exists!
                if (graphBridge != null && !string.IsNullOrWhiteSpace(run.PeerRunId))
                {
                    var peer = await runs.GetAsync(run.PeerRunId!, ct);
                    if (peer != null)
                    {
                        await graphBridge.SendAsync(new GraphBridgeEnvelope(
                            Id: Guid.NewGuid().ToString("N"),
                            FromRunId: run.Id,
                            FromScenarioId: run.ScenarioId,
                            FromDirector: SceneStage3DRoles.Director,
                            ToRunId: peer.Id,
                            ToScenarioId: peer.ScenarioId,
                            ToDirector: SceneVideoRoles.Director,
                            WorkspaceId: run.WorkspaceId,
                            Kind: "handoff",
                            Intent: "stage-verified",
                            ShotId: state.Input.ShotId,
                            StageId: state.CurrentStageId,
                            StageRevision: state.CurrentRevision,
                            CapturedPassAssetIds: null,
                            Summary: $"Verified 3D stage {state.CurrentStageId} (rev {state.CurrentRevision}) committed to Scene Memory.",
                            SentAt: DateTimeOffset.UtcNow), ct);
                    }
                }

                state.CanIntervene = false;
                run.Phase = "finish";
                run.Status = "completed";
                run.Question = null;
                return $"3D Stage {state.CurrentStageId} (rev {state.CurrentRevision}) verified and saved to Scene Memory.";
            }

            default:
                run.Status = "completed";
                return "3D Stage completed.";
        }
    }

    private async Task<string> ResumeFromHumanAsync(AgentRun run, SceneStage3DState state, CancellationToken ct)
    {
        var retryStep = run.Question?.Kind == "retry";
        var exhausted = run.Question?.Code == "max_attempts_reached";
        var reply = run.Reply!;
        run.Reply = null;
        run.Question = null;

        if (!string.IsNullOrWhiteSpace(reply.Text))
            state.GuidanceNote = AppendGuidance(state.GuidanceNote, reply.Text);

        switch (reply.Choice)
        {
            case "accept_current":
                run.Phase = "commit";
                return "Creator accepted current 3D scene. Committing to Scene Memory.";

            case "accept_best":
                if (state.BestCandidate != null &&
                    (state.BestCandidate.Revision != state.CurrentRevision || state.BestCandidate.StageId != state.CurrentStageId))
                {
                    var restored = await cynelo3d.CompileAsync(
                        state.CurrentStageId,
                        state.BestCandidate.Document,
                        null,
                        null,
                        $"Restored best attempt (#{state.BestCandidate.Attempt}, score {state.BestCandidate.Score}/100)",
                        "Restoring best 3D attempt...",
                        state.Input.Cynelo3DUrl,
                        ct);
                    state.CurrentStageId = restored.StageId;
                    state.CurrentRevision = restored.Revision;
                    state.CurrentGlbUrl = restored.GlbUrl;
                    state.DraftDocument = restored.Document;
                    state.LatestDiagnostics = restored.Diagnostics;
                }
                run.Phase = "commit";
                return $"Restored best attempt (#{state.BestCandidate?.Attempt ?? state.Attempt}) and committing to Scene Memory.";

            default:
                // A blank retry must never bypass the failed specialist or compile an empty draft.
                if (retryStep && string.IsNullOrWhiteSpace(reply.Text))
                    return $"Retrying 3D {run.Phase}.";
                // New creative guidance starts a fresh attempt.
                if (state.Attempt >= state.MaxAutoIterations)
                {
                    state.Attempt = 1;
                    state.Attempts.Clear();
                    state.SelfHealPasses = 0;
                    state.LastRepairSignature = null;
                }
                state.FailureExplanation = null;
                if (exhausted && reply.Choice == "guide" && string.IsNullOrWhiteSpace(reply.Text) &&
                    Stage3DTransitionRepair.TryApply(state))
                {
                    run.Phase = "compile";
                    return "Rechecking framing with cuts at the failed camera transitions.";
                }
                run.Phase = !string.IsNullOrWhiteSpace(reply.Text)
                    ? "architect"
                    : (state.PendingTargetAgent switch
                    {
                        SceneStage3DRoles.Architect => "architect",
                        SceneStage3DRoles.Blocking => "blocking",
                        _ => "cinematography"
                    });
                return "Resuming 3D Stage agents with creator guidance.";
        }
    }

    private async Task CommitSpatialTruthToSceneMemoryAsync(AgentRun run, SceneStage3DState state, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(run.WorkspaceId) || state.DraftDocument is not { ValueKind: JsonValueKind.Object } doc)
            return;

        var workspace = await memory.GetAsync(run.WorkspaceId, ct);

        // 1. Ensure Location entity exists in Scene Memory & save SceneSetBlueprint
        string locationId = state.LocationEntityId ?? "";
        string setName = "Studio Stage";
        string envType = "InteriorRoom";
        double w = 6.0, d = 6.0, h = 3.2;
        string atmosphere = "neutral";
        var openings = new List<SceneWallOpening>();

        if (JsonElementValues.TryObject(doc, "set", out var setEl))
        {
            setName = JsonElementValues.ReadString(setEl, "name", setName);
            envType = JsonElementValues.ReadString(setEl, "environmentType", envType);
            var width = JsonElementValues.Read(setEl, "width", 0);
            if (width > 0) w = width;
            var depth = JsonElementValues.Read(setEl, "depth", 0);
            if (depth > 0) d = depth;
            var height = JsonElementValues.Read(setEl, "height", 0);
            if (height > 0) h = height;
            atmosphere = JsonElementValues.ReadString(setEl, "atmosphere", atmosphere);
            if (JsonElementValues.TryArray(setEl, "openings", out var opArr))
            {
                foreach (var op in opArr.EnumerateArray())
                {
                    if (op.ValueKind != JsonValueKind.Object) continue;
                    openings.Add(new SceneWallOpening(
                        JsonElementValues.ReadString(op, "kind", "Window"),
                        JsonElementValues.ReadString(op, "wall", "West"),
                        JsonElementValues.Read(op, "offsetMeters", 0),
                        JsonElementValues.Read(op, "widthMeters", 1.4),
                        JsonElementValues.Read(op, "heightMeters", 1.3),
                        JsonElementValues.Read(op, "sillHeightMeters", 0.9)));
                }
            }
        }

        var locEntity = workspace.Entities.FirstOrDefault(e => e.Kind == "Location");
        if (locEntity == null)
        {
            workspace = await memory.AddEntityAsync(run.WorkspaceId, setName, "Location", ct);
            locEntity = workspace.Entities.First(e => e.Kind == "Location");
        }
        locationId = locEntity.Id;
        state.LocationEntityId = locationId;

        var anchoredFurniture = new List<SceneAnchoredFurniture>();
        var entityTransforms = new List<SceneEntityShotTransform>();
        var entityNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (JsonElementValues.TryArray(doc, "entities", out var entArr))
        {
            foreach (var ent in entArr.EnumerateArray())
            {
                if (ent.ValueKind != JsonValueKind.Object) continue;
                var eid = JsonElementValues.ReadString(ent, "id");
                var ename = JsonElementValues.ReadString(ent, "name", eid);
                var ekind = JsonElementValues.ReadString(ent, "kind", "Prop");
                var eshape = JsonElementValues.ReadString(ent, "shape", "Box");
                if (string.IsNullOrWhiteSpace(eid)) continue;
                entityNames[eid] = ename;

                var scale = ReadVec3(ent, "scale", new SceneVec3(0.5, 0.5, 0.5));
                var pos = ReadVec3(ent, "initialPosition", new SceneVec3(0, 0, 0));
                double rotY = JsonElementValues.Read(ent, "initialRotationY", 0);
                string? holder = JsonElementValues.ReadStringOrNull(ent, "initialHolderEntityId");
                string? surf = JsonElementValues.ReadStringOrNull(ent, "initialSurfaceEntityId");

                string assetSource = "parametric_kit";
                List<SceneKitbashPart>? kitbashParts = null;
                string? extGlb = null;
                if (JsonElementValues.TryObject(ent, "asset", out var assetEl))
                {
                    assetSource = JsonElementValues.ReadString(assetEl, "sourceKind", assetSource);
                    extGlb = JsonElementValues.ReadStringOrNull(assetEl, "externalGlbUri");
                    if (JsonElementValues.TryArray(assetEl, "kitbashParts", out var kpArr))
                    {
                        kitbashParts = [];
                        foreach (var kp in kpArr.EnumerateArray())
                        {
                            if (kp.ValueKind != JsonValueKind.Object) continue;
                            kitbashParts.Add(new SceneKitbashPart(
                                JsonElementValues.ReadString(kp, "name", "part"),
                                JsonElementValues.ReadString(kp, "primitive", "Box"),
                                ReadVec3(kp, "localCenter", new SceneVec3(0, 0.5, 0)),
                                ReadVec3(kp, "size", new SceneVec3(0.3, 0.3, 0.3))));
                        }
                    }
                }

                await memory.SaveEntitySpatialProfileAsync(run.WorkspaceId, new SceneEntitySpatialProfile(
                    run.WorkspaceId,
                    eid,
                    ename,
                    ekind,
                    eshape,
                    Math.Max(0.05, scale.X),
                    Math.Max(0.05, scale.Y),
                    Math.Max(0.05, scale.Z),
                    assetSource,
                    kitbashParts,
                    extGlb,
                    null,
                    null,
                    DateTimeOffset.UtcNow), ct);

                if (string.Equals(ekind, "Furniture", StringComparison.OrdinalIgnoreCase))
                {
                    anchoredFurniture.Add(new SceneAnchoredFurniture(eid, ename, eshape, pos, rotY, scale));
                }

                // Pull end position from diagnostics if available
                var endPos = pos;
                IReadOnlyList<SceneMotionSample>? path = null;
                if (state.LatestDiagnostics is { ValueKind: JsonValueKind.Object } diag &&
                    JsonElementValues.TryArray(diag, "entities", out var diagEnts))
                {
                    var match = diagEnts.EnumerateArray().FirstOrDefault(x =>
                        x.ValueKind == JsonValueKind.Object &&
                        string.Equals(JsonElementValues.ReadString(x, "entityId"), eid, StringComparison.OrdinalIgnoreCase));
                    if (match.ValueKind == JsonValueKind.Object)
                    {
                        endPos = ReadVec3(match, "endPosition", pos);
                        path = SceneMotionPath.Read(match);
                    }
                }

                entityTransforms.Add(new SceneEntityShotTransform(
                    eid, ename, path?.First().Position ?? pos, rotY, path?.Last().Position ?? endPos,
                    rotY, "standing", holder, holder, surf, surf, path));
            }
        }

        await memory.SaveSetBlueprintAsync(run.WorkspaceId, new SceneSetBlueprint(
            run.WorkspaceId, locationId, setName, envType, w, d, h, atmosphere, openings, anchoredFurniture, DateTimeOffset.UtcNow), ct);

        // 2. Save verified 6-DOF camera & shot staging
        var verifiedCameras = new List<SceneVerifiedCameraShot>();
        if (state.LatestDiagnostics is { ValueKind: JsonValueKind.Object } dObj &&
            JsonElementValues.TryArray(dObj, "shots", out var dShots))
        {
            foreach (var ds in dShots.EnumerateArray())
            {
                if (ds.ValueKind != JsonValueKind.Object) continue;
                var sid = JsonElementValues.ReadString(ds, "shotId", "s1");
                double sStart = JsonElementValues.Read(ds, "startSec", 0);
                double sEnd = JsonElementValues.Read(ds, "endSec", 5);
                var samples = JsonElementValues.TryArray(ds, "samples", out var smp)
                    ? smp.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object).ToArray()
                    : [];
                var firstS = samples.FirstOrDefault();
                var lastS = samples.LastOrDefault();
                var midS = samples.Length > 1 ? samples[1] : firstS;

                var traj = JsonElementValues.ReadStringOrNull(ds, "screenTrajectorySummary");
                var contIn = JsonElementValues.ReadString(ds, "continuityIn", "Cut");
                // First shot of a 30s/3×10s plan serializes transitionDurationSec as JSON null.
                double? transDur = JsonElementValues.ReadNullable(ds, "transitionDurationSec");

                verifiedCameras.Add(new SceneVerifiedCameraShot(
                    sid,
                    sStart,
                    sEnd,
                    JsonElementValues.ReadString(ds, "shotSize", "MS"),
                    JsonElementValues.ReadString(ds, "angle", "EyeLevel"),
                    JsonElementValues.ReadString(ds, "movement", "DollyIn"),
                    JsonElementValues.ReadString(ds, "framingMode", "SubjectTrack"),
                    midS.ValueKind == JsonValueKind.Object ? JsonElementValues.Read(midS, "lensMm", 35.0) : 35.0,
                    firstS.ValueKind == JsonValueKind.Object ? ReadVec3(firstS, "cameraPosition", new(0, 1.5, 4)) : new(0, 1.5, 4),
                    firstS.ValueKind == JsonValueKind.Object ? ReadVec3(firstS, "cameraLookAt", new(0, 1.2, 0)) : new(0, 1.2, 0),
                    lastS.ValueKind == JsonValueKind.Object ? ReadVec3(lastS, "cameraPosition", new(0, 1.5, 3)) : new(0, 1.5, 3),
                    lastS.ValueKind == JsonValueKind.Object ? ReadVec3(lastS, "cameraLookAt", new(0, 1.2, 0)) : new(0, 1.2, 0),
                    midS.ValueKind == JsonValueKind.Object ? JsonElementValues.Read(midS, "pitchDeg", 0) : 0,
                    midS.ValueKind == JsonValueKind.Object ? JsonElementValues.Read(midS, "azimuthDeg", 0) : 0,
                    JsonElementValues.ReadStringOrNull(ds, "targetEntityId"),
                    JsonElementValues.ReadString(ds, "measuredMotionDirection"),
                    contIn,
                    transDur,
                    traj));
            }
        }

        // 3. Extract chronological 3D action beats & grounded sound/foley cues for AI Video Graph lock
        string ResolveEntityLabel(string? id) =>
            !string.IsNullOrWhiteSpace(id) && entityNames.TryGetValue(id, out var nm) ? nm : (id ?? "");

        var actionBeats = new List<string>();
        if (JsonElementValues.TryArray(doc, "actionClips", out var acArr))
        {
            foreach (var ac in acArr.EnumerateArray())
            {
                if (ac.ValueKind != JsonValueKind.Object) continue;
                double aStart = JsonElementValues.Read(ac, "startSec", 0);
                double aEnd = JsonElementValues.Read(ac, "endSec", aStart);
                var actor = ResolveEntityLabel(JsonElementValues.ReadStringOrNull(ac, "entityId"));
                var action = JsonElementValues.ReadString(ac, "action", "WalkTo");
                var span = JsonElementValues.ReadStringOrNull(ac, "promptSpan");
                var target = ResolveEntityLabel(JsonElementValues.ReadStringOrNull(ac, "targetEntityId"));
                var held = ResolveEntityLabel(JsonElementValues.ReadStringOrNull(ac, "heldObjectId"));
                var detail = !string.IsNullOrWhiteSpace(span)
                    ? $"{actor} {span}".Trim()
                    : $"{actor} {action} {held} {target}".Trim();
                if (!string.IsNullOrWhiteSpace(detail))
                    actionBeats.Add($"{aStart:0.#}s-{aEnd:0.#}s: {detail}");
            }
        }

        var soundCues = new List<string>();
        JsonElement soundArrEl = default;
        bool hasSoundArr = JsonElementValues.TryArray(doc, "soundCues", out soundArrEl) ||
                           (state.LatestDiagnostics is { ValueKind: JsonValueKind.Object } sdObj &&
                            JsonElementValues.TryArray(sdObj, "soundCues", out soundArrEl));
        if (hasSoundArr)
        {
            foreach (var sc in soundArrEl.EnumerateArray())
            {
                if (sc.ValueKind != JsonValueKind.Object) continue;
                double scStart = JsonElementValues.Read(sc, "startSec", 0);
                double scEnd = JsonElementValues.Read(sc, "endSec", scStart);
                var kind = JsonElementValues.ReadString(sc, "kind", "foley");
                var desc = JsonElementValues.ReadString(sc, "description");
                if (!string.IsNullOrWhiteSpace(desc))
                    soundCues.Add($"{scStart:0.#}s-{scEnd:0.#}s [{kind}]: {desc}");
            }
        }

        double durationSec = JsonElementValues.Read(doc, "durationSec", 10.0);
        var shotKey = !string.IsNullOrWhiteSpace(state.Input.ShotId) ? state.Input.ShotId! : $"stage_{state.CurrentStageId}";
        await memory.SaveShotStagingAsync(run.WorkspaceId, new SceneShotStaging(
            run.WorkspaceId,
            shotKey,
            state.CurrentStageId ?? "",
            state.CurrentRevision,
            durationSec,
            1,
            state.LatestCritique?.Score ?? 90,
            entityTransforms,
            verifiedCameras,
            null,
            state.LatestCritique?.Summary ?? "Verified 3D stage",
            DateTimeOffset.UtcNow,
            actionBeats.Count > 0 ? actionBeats : null,
            soundCues.Count > 0 ? soundCues : null), ct);
    }

    private static object? BuildCynelo3DSeed(SceneWorkspace workspace)
    {
        if (workspace.Entities.Count == 0) return null;
        var loc = workspace.Entities.FirstOrDefault(e => e.Kind == "Location");
        return new
        {
            storyId = workspace.Connection?.StoryId ?? workspace.Id,
            location = loc == null ? null : new { entityId = loc.Id, name = loc.Name, landmarks = Array.Empty<string>() },
            entities = workspace.Entities
                .Where(e => e.Kind is "Character" or "Object")
                .Select(e => new { entityId = e.Id, name = e.Name, type = e.Kind.ToLowerInvariant() })
                .ToArray(),
            startFacts = Array.Empty<object>(),
            previousShotEndTransforms = new Dictionary<string, object>()
        };
    }

    private static SceneVec3 ReadVec3(JsonElement parent, string prop, SceneVec3 fallback)
    {
        if (!JsonElementValues.TryObject(parent, prop, out var v))
            return fallback;
        double x = JsonElementValues.Read(v, "x", fallback.X);
        double y = JsonElementValues.Read(v, "y", fallback.Y);
        double z = JsonElementValues.Read(v, "z", fallback.Z);
        return new SceneVec3(x, y, z);
    }

    private async Task ToolTraceAsync(
        AgentRunLease lease,
        string agentRole,
        string capabilityName,
        string capabilityKind,
        string phase,
        string operation,
        Func<Task> action,
        CancellationToken ct)
    {
        var exId = Guid.NewGuid().ToString("N");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await runs.ActivityAsync(lease, agentRole, $"{operation} via {capabilityName}", ct,
            new(agentRole, capabilityName, phase, exId, "agent", capabilityKind, Operation: operation, Outcome: "started"));
        try
        {
            await action();
            sw.Stop();
            await runs.ActivityAsync(lease, capabilityName, $"{operation} completed", ct,
                new(capabilityName, agentRole, phase, exId, capabilityKind, "agent", Operation: operation, Outcome: "completed", DurationMs: sw.ElapsedMilliseconds));
        }
        catch (Exception ex)
        {
            sw.Stop();
            await runs.ActivityAsync(lease, capabilityName, $"{operation} failed: {Stage3DStepFailure.Flatten(ex)}", ct,
                new(capabilityName, agentRole, phase, exId, capabilityKind, "agent", Operation: operation, Outcome: "failed", DurationMs: sw.ElapsedMilliseconds));
            throw;
        }
    }

    private static IReadOnlyList<AgentChoice> BuildChoices(SceneStage3DState state, bool isEscalation)
    {
        if (!isEscalation) return InterventionChoices;

        var choices = new List<AgentChoice>();
        if (state.BestCandidate != null)
        {
            choices.Add(new AgentChoice(
                "accept_best",
                $"Use best attempt (#{state.BestCandidate.Attempt}, score {state.BestCandidate.Score}/100)",
                Recommended: true));
        }
        choices.Add(new AgentChoice("guide", "Guide 3D Director / apply annotations", Recommended: state.BestCandidate == null));
        if (state.CurrentStageId != null &&
            (state.BestCandidate?.StageId != state.CurrentStageId || state.BestCandidate.Revision != state.CurrentRevision))
            choices.Add(new AgentChoice("accept_current", $"Keep latest attempt (#{state.Attempt})"));
        return choices;
    }

    private static void Ask(AgentRun run, string kind, string prompt, IReadOnlyList<AgentChoice> choices, string? code = null)
    {
        run.Status = "waiting";
        run.Question = new AgentQuestion(Guid.NewGuid().ToString("N"), kind, prompt, choices, AllowFreeText: true, Code: code);
    }

    private static string AppendGuidance(string? existing, string incoming) =>
        string.IsNullOrWhiteSpace(existing) ? incoming.Trim() : $"{existing.Trim()}\n{incoming.Trim()}";

    private static string? DetectPhaseLoop(SceneStage3DState state, string phase)
    {
        var key = $"{phase}:{state.Attempt}";
        var history = state.RecentPhaseKeys;
        history.Add(key);
        if (history.Count > 24)
            history.RemoveRange(0, history.Count - 24);

        var n = history.Count;
        if (n >= 5 && history.Skip(n - 5).All(k => k == key))
            return $"phase '{phase}' repeated 5 times on attempt {state.Attempt}";
        if (n >= 8)
        {
            var a = history[n - 1];
            var b = history[n - 2];
            if (a != b &&
                history[n - 3] == a && history[n - 4] == b &&
                history[n - 5] == a && history[n - 6] == b &&
                history[n - 7] == a && history[n - 8] == b)
                return $"oscillating between '{b}' and '{a}'";
        }
        return null;
    }
}
