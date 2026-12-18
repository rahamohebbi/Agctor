using AgctorSDK.Core.Workflows;
using Xunit;

namespace AgctorSDK.Core.Tests.Workflows;

/// <summary>
/// 3D Director must turn critic findings into specialist repair orders instead of
/// pausing for the creator after a few weak camera/wall attempts.
/// </summary>
public sealed class Stage3DDirectorRepairRouterTests
{
    private static Stage3DRepairFinding Pitch(string? shot = "s2") =>
        Stage3DDirectorRepairRouter.FromTelemetry("pitch_too_steep", SceneStage3DRoles.Cinematographer, shot, "pitch 72°");

    private static Stage3DRepairFinding Wall() =>
        Stage3DDirectorRepairRouter.FromTelemetry("backdrop_out_of_frame", SceneStage3DRoles.Blocking, "s1", "wall out of frame");

    [Fact]
    public void FromTelemetry_MapsPitchAndWall_ToSpecialistFixes()
    {
        var pitch = Pitch();
        Assert.Equal(SceneStage3DRoles.Cinematographer, pitch.TargetAgent);
        Assert.Contains("pitchOffsetDeg", pitch.Fix, StringComparison.OrdinalIgnoreCase);

        var wall = Wall();
        Assert.Equal(SceneStage3DRoles.Blocking, wall.TargetAgent);
        Assert.Contains("AgainstWall North", wall.Fix, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InferFromProse_MapsPitchJumpFramingAndProjection()
    {
        var findings = Stage3DDirectorRepairRouter.InferFromProse(
        [
            "Camera pitch is 72° top-down",
            "Camera jumped 22m between shots",
            "Maya is outside the viewport",
            "Projection wall never stayed in frame"
        ], [], SceneStage3DRoles.Cinematographer);

        Assert.Contains(findings, f => f.Code == "pitch_too_steep");
        Assert.Contains(findings, f => f.Code == "abrupt_camera_jump");
        Assert.Contains(findings, f => f.Code == "target_out_of_frame");
        Assert.Contains(findings, f => f.Code == "backdrop_out_of_frame" && f.TargetAgent == SceneStage3DRoles.Blocking);
    }

    [Fact]
    public void Plan_DispatchesCinematographer_BeforeMaxAttempts()
    {
        var plan = Stage3DDirectorRepairRouter.Plan([Pitch()], SceneStage3DRoles.Cinematographer, attempt: 1, maxAutoIterations: 3, selfHealPasses: 0, lastRepairSignature: null);
        Assert.Equal(Stage3DDirectorRepairRouter.Dispatch, plan.Action);
        Assert.Equal(SceneStage3DRoles.Cinematographer, plan.TargetAgent);
        Assert.Equal("cinematography", plan.Phase);
        Assert.Contains("pitchOffsetDeg", plan.Guidance, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Plan_SelfHealsCameraFindings_InsteadOfEscalating()
    {
        var plan = Stage3DDirectorRepairRouter.Plan(
            [Pitch(), Wall()],
            SceneStage3DRoles.Cinematographer,
            attempt: 3,
            maxAutoIterations: 3,
            selfHealPasses: 0,
            lastRepairSignature: "pitch_too_steep");
        Assert.Equal(Stage3DDirectorRepairRouter.SelfHeal, plan.Action);
        Assert.NotEqual(Stage3DDirectorRepairRouter.Escalate, plan.Action);
        Assert.Contains("pitch_too_steep", plan.Signature);
        Assert.Contains("backdrop_out_of_frame", plan.Signature);
    }

    [Fact]
    public void Plan_EscalatesUnstructuredIssues_AtMaxAttempts()
    {
        var plan = Stage3DDirectorRepairRouter.Plan(
            [],
            SceneStage3DRoles.Cinematographer,
            attempt: 3,
            maxAutoIterations: 3,
            selfHealPasses: 0,
            lastRepairSignature: null);
        Assert.Equal(Stage3DDirectorRepairRouter.Escalate, plan.Action);
    }

    [Fact]
    public void Plan_RoutesWallToBlocker_AfterCameraAttempt()
    {
        var plan = Stage3DDirectorRepairRouter.Plan(
            [Pitch(), Wall()],
            SceneStage3DRoles.Cinematographer,
            attempt: 2,
            maxAutoIterations: 3,
            selfHealPasses: 0,
            lastRepairSignature: "pitch_too_steep",
            lastTargetAgent: SceneStage3DRoles.Cinematographer);
        Assert.Equal(Stage3DDirectorRepairRouter.Dispatch, plan.Action);
        Assert.Equal(SceneStage3DRoles.Blocking, plan.TargetAgent);
        Assert.Equal("blocking", plan.Phase);
    }

    [Fact]
    public void Plan_EscalatesWhenSelfHealSignatureRepeats()
    {
        var sig = Stage3DDirectorRepairRouter.Signature([Pitch()]);
        Assert.NotEqual(sig, Stage3DDirectorRepairRouter.Signature([Pitch("s3")]));
        var plan = Stage3DDirectorRepairRouter.Plan(
            [Pitch()],
            SceneStage3DRoles.Cinematographer,
            attempt: 3,
            maxAutoIterations: 3,
            selfHealPasses: 1,
            lastRepairSignature: sig);
        Assert.Equal(Stage3DDirectorRepairRouter.Escalate, plan.Action);
    }
}
