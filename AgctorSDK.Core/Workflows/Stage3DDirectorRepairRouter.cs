using System;
using System.Collections.Generic;
using System.Linq;

namespace AgctorSDK.Core.Workflows;

/// <summary>
/// 3D Director policy: turn critic findings (pitch, framing, wall, continuity) into a repair
/// order for Cinematographer or Spatial Blocking. Self-healable camera/wall issues retry
/// instead of escalating to the creator after a few weak LLM attempts.
/// </summary>
public static class Stage3DDirectorRepairRouter
{
    public const string Dispatch = "dispatch";
    public const string SelfHeal = "selfheal";
    public const string Escalate = "escalate";
    public const int ExtraSelfHealPasses = 2;

    public static readonly HashSet<string> SelfHealCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "pitch_too_steep",
        "dolly_not_forward",
        "backdrop_out_of_frame",
        "target_out_of_frame",
        "interaction_out_of_frame",
        "abrupt_camera_jump",
        "shot_camera_jump"
    };

    public static string DefaultFix(string code) => code.Trim().ToLowerInvariant() switch
    {
        "pitch_too_steep" =>
            "EyeLevel/LowAngle: pitchOffsetDeg<=12, heightOffsetMeters<=0.3; never HighAngle/Overhead (69–79° top-down is a fail).",
        "dolly_not_forward" =>
            "DollyIn azimuthOffsetDeg=0 so the camera pushes on world Z; do not truck sideways.",
        "backdrop_out_of_frame" =>
            "Place the projection/Screen AgainstWall North at ~2.8x1.55 so a Z-axis dolly keeps it in frame.",
        "target_out_of_frame" =>
            "framingMode=SubjectTrack and Follow (or Z-axis DollyIn) so the walking subject stays in frame.",
        "interaction_out_of_frame" =>
            "Frame both performers with TwoShot and secondaryEntityId or track the smaller subject for its close-up. Check the arrival and landing before cutting away.",
        "abrupt_camera_jump" or "shot_camera_jump" =>
            "continuityIn=Blend, transitionDurationSec>=1.4, azimuthOffsetDeg within 42° of the previous shot.",
        _ => "Repair the flagged 3D issue with numeric camera or placement changes."
    };

    public static string TargetFor(string code, string? telemetryTarget = null)
    {
        if (string.Equals(code, "backdrop_out_of_frame", StringComparison.OrdinalIgnoreCase))
            return SceneStage3DRoles.Blocking;
        if (!string.IsNullOrWhiteSpace(telemetryTarget))
        {
            if (telemetryTarget.Contains("Block", StringComparison.OrdinalIgnoreCase) ||
                telemetryTarget.Contains("Spatial", StringComparison.OrdinalIgnoreCase))
                return SceneStage3DRoles.Blocking;
            if (telemetryTarget.Contains("Architect", StringComparison.OrdinalIgnoreCase) ||
                telemetryTarget.Contains("Asset", StringComparison.OrdinalIgnoreCase))
                return SceneStage3DRoles.Architect;
        }
        return SceneStage3DRoles.Cinematographer;
    }

    public static string PhaseFor(string targetAgent) => targetAgent switch
    {
        SceneStage3DRoles.Architect => "architect",
        SceneStage3DRoles.Blocking => "blocking",
        _ => "cinematography"
    };

    public static Stage3DRepairFinding FromTelemetry(
        string code,
        string? targetAgent = null,
        string? shotId = null,
        string? message = null) =>
        new(code, TargetFor(code, targetAgent), DefaultFix(code), shotId, message);

    public static IReadOnlyList<Stage3DRepairFinding> InferFromProse(
        IEnumerable<string>? issues,
        IEnumerable<string>? fixes,
        string fallbackTarget)
    {
        var findings = new List<Stage3DRepairFinding>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in (issues ?? []).Concat(fixes ?? []))
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            var code = InferCode(text);
            if (code == null || !seen.Add(code)) continue;
            findings.Add(FromTelemetry(code, fallbackTarget, message: text));
        }
        return findings;
    }

    public static Stage3DRepairPlan Plan(
        IReadOnlyList<Stage3DRepairFinding> findings,
        string fallbackTargetAgent,
        int attempt,
        int maxAutoIterations,
        int selfHealPasses,
        string? lastRepairSignature,
        string? lastTargetAgent = null)
    {
        var repairs = findings.Count > 0
            ? findings
            : Array.Empty<Stage3DRepairFinding>();
        var signature = Signature(repairs);
        var target = PickTarget(repairs, fallbackTargetAgent, lastTargetAgent);
        var phase = PhaseFor(target);
        var guidance = repairs.Count == 0
            ? "Retry the last critic issue with Blend, SubjectTrack, and a Z-axis camera."
            : string.Join(" ", repairs.Select(r => r.Fix).Distinct(StringComparer.OrdinalIgnoreCase));

        bool allSelfHeal = repairs.Count > 0 && repairs.All(r => SelfHealCodes.Contains(r.Code));
        bool stuckAfterHeal = allSelfHeal
            && selfHealPasses > 0
            && string.Equals(signature, lastRepairSignature, StringComparison.OrdinalIgnoreCase);

        if (attempt < maxAutoIterations)
            return new Stage3DRepairPlan(Dispatch, target, phase, repairs, guidance, signature);

        if (allSelfHeal && !stuckAfterHeal && selfHealPasses < ExtraSelfHealPasses)
            return new Stage3DRepairPlan(SelfHeal, target, phase, repairs, guidance, signature);

        return new Stage3DRepairPlan(Escalate, target, phase, repairs, guidance, signature);
    }

    public static string Signature(IEnumerable<Stage3DRepairFinding> findings) =>
        string.Join("|", findings
            .Select(f => string.IsNullOrWhiteSpace(f.ShotId)
                ? f.Code.Trim().ToLowerInvariant()
                : $"{f.Code.Trim()}:{f.ShotId.Trim()}".ToLowerInvariant())
            .Distinct()
            .OrderBy(c => c, StringComparer.Ordinal));

    private static string PickTarget(
        IReadOnlyList<Stage3DRepairFinding> repairs,
        string fallbackTargetAgent,
        string? lastTargetAgent)
    {
        if (repairs.Count == 0)
            return string.IsNullOrWhiteSpace(fallbackTargetAgent) ? SceneStage3DRoles.Cinematographer : fallbackTargetAgent;

        bool hasCine = repairs.Any(r => r.TargetAgent == SceneStage3DRoles.Cinematographer);
        bool hasBlock = repairs.Any(r => r.TargetAgent == SceneStage3DRoles.Blocking);
        bool hasArch = repairs.Any(r => r.TargetAgent == SceneStage3DRoles.Architect);

        // Alternate camera → blocking so each specialist mailbox receives the Director's order.
        if (hasCine && hasBlock && lastTargetAgent == SceneStage3DRoles.Cinematographer)
            return SceneStage3DRoles.Blocking;
        if (hasCine && hasBlock && lastTargetAgent == SceneStage3DRoles.Blocking)
            return SceneStage3DRoles.Cinematographer;
        if (hasCine) return SceneStage3DRoles.Cinematographer;
        if (hasBlock) return SceneStage3DRoles.Blocking;
        if (hasArch) return SceneStage3DRoles.Architect;
        return repairs[0].TargetAgent;
    }

    private static string? InferCode(string text)
    {
        if (text.Contains("pitch", StringComparison.OrdinalIgnoreCase)
            || text.Contains("top-down", StringComparison.OrdinalIgnoreCase)
            || text.Contains("69", StringComparison.Ordinal))
            return "pitch_too_steep";
        if (text.Contains("projection", StringComparison.OrdinalIgnoreCase)
            || text.Contains("backdrop", StringComparison.OrdinalIgnoreCase))
            return "backdrop_out_of_frame";
        if (text.Contains("jumped", StringComparison.OrdinalIgnoreCase)
            || text.Contains("20m", StringComparison.OrdinalIgnoreCase)
            || text.Contains("jump cut", StringComparison.OrdinalIgnoreCase))
            return "abrupt_camera_jump";
        if (text.Contains("viewport", StringComparison.OrdinalIgnoreCase)
            || text.Contains("out of frame", StringComparison.OrdinalIgnoreCase)
            || text.Contains("unframed", StringComparison.OrdinalIgnoreCase))
            return "target_out_of_frame";
        if ((text.Contains("dolly", StringComparison.OrdinalIgnoreCase) &&
             (text.Contains("truck", StringComparison.OrdinalIgnoreCase) || text.Contains("sideways", StringComparison.OrdinalIgnoreCase)))
            || text.Contains("dolly_not_forward", StringComparison.OrdinalIgnoreCase))
            return "dolly_not_forward";
        return null;
    }
}
