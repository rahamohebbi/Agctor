namespace Agctor.A2A;

/// <summary>
/// Host settings for the A2A adapter. The actor runtime does not read these.
/// </summary>
public sealed class AgctorA2AOptions
{
    /// <summary>Name written on the Agent Card.</summary>
    public string Name { get; set; } = "Agctor";

    /// <summary>Description written on the Agent Card.</summary>
    public string Description { get; set; } = "Agctor actors exposed over the Agent2Agent protocol.";

    /// <summary>Agent version written on the Agent Card. This is not the protocol version.</summary>
    public string AgentVersion { get; set; } = "1.0.0";

    /// <summary>JSON-RPC path. The well-known card path is fixed by the protocol.</summary>
    public string JsonRpcPath { get; set; } = "/a2a";

    /// <summary>
    /// Fixed budget given to <c>ITimeoutSupervisor</c> for one actor call.
    /// Progress updates do not extend it.
    /// </summary>
    public TimeSpan ActorTimeout { get; set; } = TimeSpan.FromMinutes(2);
}

/// <summary>
/// Header and metadata names the adapter shares with actors.
/// <see cref="TraceId"/> matches the key already used by the activity tracker.
/// </summary>
public static class AgctorA2AHeaders
{
    public const string AgentCardUrl = "A2A-Agent-Card";
    public const string SkillId = "agctorSkillId";
    public const string TraceId = "trace-id";
    public const string TraceParent = "traceparent";
    public const string TimeoutMs = "A2A-Timeout-Ms";
}

/// <summary>
/// Card fields the Agctor client needs. The SDK card can be richer; actors only need these.
/// </summary>
public sealed class AgctorRemoteCard
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string ProtocolVersion { get; init; }
    public required IReadOnlyList<AgctorRemoteSkill> Skills { get; init; }
}

/// <summary>One skill on a remote card.</summary>
public sealed class AgctorRemoteSkill
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
}

/// <summary>What the client sends to a remote agent.</summary>
public sealed class AgctorA2ACall
{
    public required Uri AgentCardUrl { get; init; }
    public required string Text { get; init; }
    public string? SkillId { get; init; }
    public string? TraceId { get; init; }
    public string? TraceParent { get; init; }
    public TimeSpan? Timeout { get; init; }
}

/// <summary>One event from a remote SSE stream, reduced to the fields actors care about.</summary>
public sealed class AgctorA2AStreamUpdate
{
    public string? State { get; init; }
    public string? ArtifactText { get; init; }
}
