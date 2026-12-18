using System.Text.Json;
using System.Text.Json.Serialization;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Workflows;

namespace AgctorSDK.Host.Services.Stage3DWorkflow;

public sealed class Stage3DOptions
{
    public bool WorkerEnabled { get; set; } = true;
    public string Cynelo3DUrl { get; set; } = "http://127.0.0.1:5090";
    public int MaxAutoIterations { get; set; } = 3;
    public bool RequestVisualSnapshots { get; set; } = true;
}

public sealed record Stage3DReferenceImage(
    string Name,
    string Role = "Layout",
    string MimeType = "image/jpeg",
    string Base64Data = "");

public sealed record StartStage3DRun(
    string RequestId,
    string Prompt,
    string? WorkspaceId = null,
    string? StoryMode = null,
    string? ProjectId = null,
    string? StoryId = null,
    string? ShotId = null,
    string? ExistingStageId = null,
    double? DurationSeconds = null,
    bool AutoDuration = true,
    string AspectRatio = "16:9",
    string? Model = null,
    string? Cynelo3DUrl = null,
    int MaxAutoIterations = 3,
    IReadOnlyList<Stage3DReferenceImage>? ReferenceImages = null,
    JsonElement? Annotations = null,
    string? PeerVideoRunId = null);

public sealed record Stage3DAttemptRecord(
    int Attempt,
    string StageId,
    int Revision,
    int Score,
    bool Passed,
    string TargetAgent,
    IReadOnlyList<string> Issues,
    string Summary,
    DateTimeOffset CompletedAt);

public sealed record Stage3DBestCandidate(
    int Attempt,
    string StageId,
    int Revision,
    int Score,
    string Summary,
    JsonElement Document);

public sealed record Stage3DCritiqueReport(
    bool Passed,
    int Score,
    string TargetAgent,
    string Summary,
    IReadOnlyList<string> Issues,
    IReadOnlyList<string> ConcreteFixes,
    string? RootCauseExplanation = null,
    string? ModelUsed = null,
    IReadOnlyList<Stage3DRepairFinding>? Findings = null);

/// <summary>
/// Shared collaborative director treatment synthesized from the creator's prompt (even when incomplete).
/// Aligns Set &amp; Asset Architect, Spatial Blocking, Cinematographer, and 3D Vision Critic around a cohesive
/// 3D animation specifically engineered to condition downstream AI Video generation.
/// </summary>
public sealed record Stage3DCreativeBrief(
    string StoryIntention,
    string AiVideoConditioningGoal,
    string GapFilledSetAndProps,
    string GapFilledPerformanceArc,
    string StartingCameraPlan,
    string CameraTransitionPlan,
    string SoundAndDialoguePolicy,
    bool CameraPositionWasInferred,
    bool CameraTransitionWasInferred,
    bool SoundWasInferred);

public sealed class SceneStage3DState
{
    public StartStage3DRun Input { get; set; } = new("", "");
    public string Model { get; set; } = "";
    public string StoryName { get; set; } = "";
    public string? StoryId { get; set; }
    public string? ProjectId { get; set; }
    public string? LocationEntityId { get; set; }
    public int Attempt { get; set; } = 1;
    public int MaxAutoIterations { get; set; } = 3;
    [JsonIgnore]
    public int DisplayAttemptLimit => Math.Max(Attempt, MaxAutoIterations);
    public string? CurrentStageId { get; set; }
    public int CurrentRevision { get; set; }
    public string? CurrentGlbUrl { get; set; }
    public string? PendingTargetAgent { get; set; }
    public string? GuidanceNote { get; set; }
    public Stage3DCreativeBrief? CreativeBrief { get; set; }
    public JsonElement? DraftDocument { get; set; }
    public JsonElement? LatestDiagnostics { get; set; }
    public Stage3DCritiqueReport? LatestCritique { get; set; }
    public Stage3DBestCandidate? BestCandidate { get; set; }
    public List<Stage3DAttemptRecord> Attempts { get; set; } = [];
    /// <summary>True once Attempt 1 fails critic review so UI surfaces the non-blocking Intervene control.</summary>
    public bool CanIntervene { get; set; }
    public string? FailureExplanation { get; set; }
    /// <summary>Typed critic findings the 3D Director last dispatched to a specialist mailbox.</summary>
    public List<Stage3DRepairFinding> PendingRepairs { get; set; } = [];
    public int SelfHealPasses { get; set; }
    public string? LastRepairSignature { get; set; }

    // Loop-prevention guards (mirrors SceneVideoState hardening)
    public List<string> RecentPhaseKeys { get; set; } = [];
    public string? LastFailureSignature { get; set; }
    public int RepeatedFailureCount { get; set; }
}

public sealed record Cynelo3DCompileOutcome(
    string StageId,
    int Revision,
    string GlbUrl,
    JsonElement Document,
    JsonElement Timeline,
    JsonElement Diagnostics);

public sealed record Cynelo3DDiagnosticFrame(
    double TimeSec,
    string Pass,
    string CameraDescription,
    string Base64);

public sealed record Cynelo3DDiagnosticBundle(
    string StageId,
    int Revision,
    JsonElement Diagnostics,
    IReadOnlyList<Cynelo3DDiagnosticFrame> VisualFrames);

public interface ICynelo3DClient
{
    Task<JsonElement?> GetStageAsync(string stageId, string? baseUrlOverride, CancellationToken ct);
    Task<Cynelo3DCompileOutcome> CompileAsync(
        string? existingStageId,
        JsonElement document,
        object? sceneMemorySeed,
        IReadOnlyList<Stage3DReferenceImage>? referenceImages,
        string summaryNote,
        string progressLabel,
        string? baseUrlOverride,
        CancellationToken ct);
    Task<Cynelo3DDiagnosticBundle> GetDiagnosticsAsync(
        string stageId,
        bool includeSnapshots,
        string? baseUrlOverride,
        CancellationToken ct);
}

public interface IStage3DSetArchitect
{
    Task<JsonElement> DesignSetAndAssetsAsync(
        SceneWorkspace workspace,
        IReadOnlyList<SceneSetBlueprint> existingBlueprints,
        IReadOnlyList<SceneEntitySpatialProfile> existingProfiles,
        SceneStage3DState state,
        CancellationToken ct);
}

public interface IStage3DSpatialBlocker
{
    Task<JsonElement> PlanBlockingAndActionsAsync(
        SceneWorkspace workspace,
        IReadOnlyList<SceneShotStaging> priorStagings,
        SceneStage3DState state,
        CancellationToken ct);
}

public interface IStage3DCinematographer
{
    Task<JsonElement> PlanCinematographyAsync(
        SceneWorkspace workspace,
        IReadOnlyList<SceneShotStaging> priorStagings,
        SceneStage3DState state,
        CancellationToken ct);
}

public interface IStage3DVisionCritic
{
    Task<Stage3DCritiqueReport> EvaluateAsync(
        SceneStage3DState state,
        Cynelo3DDiagnosticBundle bundle,
        CancellationToken ct);

    Task<string> ExplainThreeAttemptFailureAsync(
        SceneStage3DState state,
        CancellationToken ct);
}
