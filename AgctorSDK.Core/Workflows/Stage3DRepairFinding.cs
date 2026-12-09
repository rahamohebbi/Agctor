using System.Collections.Generic;

namespace AgctorSDK.Core.Workflows;

/// <summary>
/// Typed visual-critic finding the 3D Director dispatches to a specialist mailbox.
/// Codes stay stable so camera/blocking retries are deterministic (Ollama specialists only).
/// </summary>
public sealed record Stage3DRepairFinding(
    string Code,
    string TargetAgent,
    string Fix,
    string? ShotId = null,
    string? Message = null);

/// <summary>Director decision: send a repair order, take a self-heal pass, or pause for the creator.</summary>
public sealed record Stage3DRepairPlan(
    string Action,
    string TargetAgent,
    string Phase,
    IReadOnlyList<Stage3DRepairFinding> Repairs,
    string Guidance,
    string Signature);
