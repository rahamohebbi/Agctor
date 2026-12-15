using System;
using System.Collections.Generic;

namespace AgctorSDK.Core.SceneMemory;

public sealed record SceneVec3(double X, double Y, double Z);

public sealed record SceneWallOpening(
    string Kind,
    string Wall,
    double OffsetMeters,
    double WidthMeters,
    double HeightMeters,
    double SillHeightMeters);

public sealed record SceneAnchoredFurniture(
    string EntityId,
    string Name,
    string ArchetypeShape,
    SceneVec3 Position,
    double RotationYRad,
    SceneVec3 Scale);

/// <summary>
/// Persistent 3D architectural set blueprint stored in Scene Memory per Location entity.
/// Keeps room dimensions, wall openings (windows/doors), and fixed furniture identical across every shot
/// in both scene-stage-3d and scene-video-chain.
/// </summary>
public sealed record SceneSetBlueprint(
    string WorkspaceId,
    string LocationEntityId,
    string Name,
    string EnvironmentType,
    double WidthMeters,
    double DepthMeters,
    double HeightMeters,
    string Atmosphere,
    IReadOnlyList<SceneWallOpening> Openings,
    IReadOnlyList<SceneAnchoredFurniture> AnchoredFurniture,
    DateTimeOffset UpdatedAt);

public sealed record SceneKitbashPart(
    string Name,
    string Primitive,
    SceneVec3 LocalCenter,
    SceneVec3 Size);

/// <summary>
/// Durable physical dimensions, attachment sockets, and Tier 1 (kitbash) / Tier 2 (generated .glb)
/// 3D asset descriptor stored per Scene Memory entity.
/// </summary>
public sealed record SceneEntitySpatialProfile(
    string WorkspaceId,
    string EntityId,
    string Name,
    string Kind,
    string ArchetypeShape,
    double WidthMeters,
    double HeightMeters,
    double DepthMeters,
    string AssetSourceKind,
    IReadOnlyList<SceneKitbashPart>? KitbashParts,
    string? ExternalGlbUri,
    double? TopSurfaceHeightRatio,
    double? SeatHeightRatio,
    DateTimeOffset UpdatedAt);

public sealed record SceneMotionSample(double TimeSec, SceneVec3 Position);

public sealed record SceneEntityShotTransform(
    string EntityId,
    string Name,
    SceneVec3 StartPosition,
    double StartRotationYRad,
    SceneVec3 EndPosition,
    double EndRotationYRad,
    string EndPosture,
    string? StartHolderEntityId,
    string? EndHolderEntityId,
    string? StartSurfaceEntityId,
    string? EndSurfaceEntityId,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<SceneMotionSample>? MotionPath = null);

public sealed record SceneVerifiedCameraShot(
    string CameraShotId,
    double StartSec,
    double EndSec,
    string ShotSize,
    string Angle,
    string Movement,
    string FramingMode,
    double LensMm,
    SceneVec3 StartPosition,
    SceneVec3 StartLookAt,
    SceneVec3 EndPosition,
    SceneVec3 EndLookAt,
    double PitchDeg,
    double AzimuthDeg,
    string? TargetEntityId,
    string CameraDescription,
    string ContinuityIn = "Cut",
    double? TransitionDurationSec = null,
    string? ScreenTrajectorySummary = null);

/// <summary>
/// Verified 3D shot blocking and 6-DOF camera trajectory committed to Scene Memory after 3D Vision Critic approval.
/// Consumed by scene-stage-3d for millimeter shot-to-shot continuity and by scene-video-chain for grounded prompts and control passes.
/// </summary>
public sealed record SceneShotStaging(
    string WorkspaceId,
    string ShotId,
    string StageId,
    int StageRevision,
    double DurationSeconds,
    int CameraAxisSide,
    int QualityScore,
    IReadOnlyList<SceneEntityShotTransform> EntityTransforms,
    IReadOnlyList<SceneVerifiedCameraShot> CameraShots,
    IReadOnlyList<string>? CapturedPassAssetIds,
    string Summary,
    DateTimeOffset VerifiedAt,
    IReadOnlyList<string>? ActionBeats = null,
    IReadOnlyList<string>? SoundCues = null);
