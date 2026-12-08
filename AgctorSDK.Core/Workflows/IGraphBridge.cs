using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AgctorSDK.Core.Workflows;

/// <summary>
/// Typed inter-graph message envelope delivered directly between independent AGCTOR Director hubs
/// (e.g. 3D Director &lt;-&gt; Video Director) without polluting Scene Memory with transient message state.
/// </summary>
public sealed record GraphBridgeEnvelope(
    string Id,
    string FromRunId,
    string FromScenarioId,
    string FromDirector,
    string ToRunId,
    string ToScenarioId,
    string ToDirector,
    string WorkspaceId,
    string Kind,
    string Intent,
    string? ShotId,
    string? StageId,
    int? StageRevision,
    IReadOnlyList<string>? CapturedPassAssetIds,
    string Summary,
    DateTimeOffset SentAt);

public sealed record PendingIntervention(string RunId, string? Note, DateTimeOffset RequestedAt);

/// <summary>
/// Coordinates explicit Director-to-Director handoffs and spatial consultations across independent graphs
/// (scene-stage-3d and scene-video-chain) while keeping each graph's AgentRun lifecycle independent.
/// </summary>
public interface IGraphBridge
{
    Task<GraphBridgeEnvelope> SendAsync(GraphBridgeEnvelope envelope, CancellationToken ct = default);
    Task<IReadOnlyList<GraphBridgeEnvelope>> ConsumeInboxAsync(string toRunId, CancellationToken ct = default);
    Task<IReadOnlyList<GraphBridgeEnvelope>> InspectHistoryAsync(string runId, CancellationToken ct = default);
}
