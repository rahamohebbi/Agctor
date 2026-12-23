using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AgctorSDK.Core.SceneMemory;

/// <summary>Manually maintained scene facts. Independent of actors, agents, models and RAG providers.</summary>
public interface ISceneMemoryStore
{
    /// <summary>Lists durable scene workspaces.</summary>
    Task<IReadOnlyList<SceneWorkspace>> ListAsync(CancellationToken cancellationToken = default);
    /// <summary>Creates an empty workspace.</summary>
    Task<SceneWorkspace> CreateAsync(string name, CancellationToken cancellationToken = default);
    /// <summary>Creates or resolves a workspace by the caller's stable application/project/story identity.</summary>
    Task<SceneWorkspace> ConnectAsync(string name, SceneWorkspaceConnection connection, string? workspaceId = null, CancellationToken cancellationToken = default);
    /// <summary>Upserts a Studio instance or explicitly links an existing discovered entity. Does not rewrite story facts.</summary>
    Task<SceneWorkspace> SyncStudioAsync(string workspaceId, string instanceKey, SceneStudioInput input, CancellationToken cancellationToken = default);
    /// <summary>Atomically replace or unlink an entity's Studio binding, preserving all scene facts and identity.</summary>
    Task<SceneWorkspace> ChangeStudioLinkAsync(string workspaceId, string entityId, string expectedRevision,
        string? instanceKey, SceneStudioInput? input, CancellationToken cancellationToken = default);
    /// <summary>Set or clear a character's baseline body description for this story.</summary>
    Task<SceneWorkspace> SaveCharacterAnatomyAsync(string workspaceId, string entityId, string expectedRevision,
        string? anatomy, CancellationToken cancellationToken = default);
    /// <summary>Apply a validated set of visual observations together, without replacing existing anatomy.</summary>
    Task<SceneWorkspace> LearnAnatomyAsync(string workspaceId, string expectedRevision,
        IReadOnlyList<SceneAnatomyObservation> observations, CancellationToken cancellationToken = default);
    /// <summary>Loads a workspace or throws KeyNotFoundException.</summary>
    Task<SceneWorkspace> GetAsync(string workspaceId, CancellationToken cancellationToken = default);
    /// <summary>Adds a named entity; names are unique within a workspace.</summary>
    Task<SceneWorkspace> AddEntityAsync(string workspaceId, string name, string kind, CancellationToken cancellationToken = default);
    /// <summary>Appends an explicit property change. Never infers state from its note.</summary>
    Task<SceneWorkspace> RecordAsync(string workspaceId, string entityId, string property, string value, string? note, CancellationToken cancellationToken = default);
    /// <summary>Sets an object's holder in one change; replaces its previous holder and preserves history.</summary>
    Task<SceneWorkspace> SetHolderAsync(string workspaceId, string objectId, string holderId, string? note, CancellationToken cancellationToken = default);
    /// <summary>Atomically applies a validated prompt preview against its original workspace revision.</summary>
    Task<SceneWorkspace> ApplyPromptAsync(string workspaceId, ScenePromptPreview preview, CancellationToken cancellationToken = default);
    /// <summary>Updates presentation metadata for an applied prompt without changing state or sequence order.</summary>
    Task<SceneWorkspace> UpdatePromptMetadataAsync(string workspaceId, string promptId, string? sceneLabel,
        string? shotLabel, double? durationSeconds, CancellationToken cancellationToken = default);
    /// <summary>Updates one shot's saved prompt/script text after a revision check, preserving entities, history, and timed events.</summary>
    Task<SceneWorkspace> UpdateShotPromptAsync(string workspaceId, string shotId, string expectedRevision,
        string prompt, CancellationToken cancellationToken = default);
    /// <summary>Records the latest accepted retake direction for one shot, independently of its script and facts.</summary>
    Task<SceneWorkspace> SaveRetakeInstructionAsync(string workspaceId, string shotId, string expectedRevision,
        string instruction, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Retake directions are not supported by this store.");
    /// <summary>Explicitly replaces only one shot's design snapshots after a revision-checked review.</summary>
    Task<SceneWorkspace> PinShotDesignsAsync(string workspaceId, string shotId, string expectedRevision, CancellationToken cancellationToken = default);
    /// <summary>Deletes one applied shot and its facts atomically, preserving entities and other shots.</summary>
    Task<SceneWorkspace> DeleteShotAsync(string workspaceId, string shotId, string expectedRevision, CancellationToken cancellationToken = default);
    Task<SceneWorkspace> SaveTimedEventAsync(string workspaceId, string shotId, string expectedRevision, SceneTimedEvent item, CancellationToken cancellationToken = default);
    Task<SceneWorkspace> DeleteTimedEventAsync(string workspaceId, string shotId, string eventId, string expectedRevision, CancellationToken cancellationToken = default);
    Task SaveBoundaryAsync(string workspaceId, SceneBoundaryObservation observation, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SceneBoundaryObservation>> ReadBoundariesAsync(string workspaceId, string? shotId = null, string? renderKey = null, CancellationToken cancellationToken = default);
    Task SaveSetBlueprintAsync(string workspaceId, SceneSetBlueprint blueprint, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Spatial set blueprints are not supported by this store.");
    Task<IReadOnlyList<SceneSetBlueprint>> ReadSetBlueprintsAsync(string workspaceId, string? locationEntityId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SceneSetBlueprint>>(Array.Empty<SceneSetBlueprint>());
    Task SaveEntitySpatialProfileAsync(string workspaceId, SceneEntitySpatialProfile profile, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Spatial entity profiles are not supported by this store.");
    Task<IReadOnlyList<SceneEntitySpatialProfile>> ReadEntitySpatialProfilesAsync(string workspaceId, string? entityId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SceneEntitySpatialProfile>>(Array.Empty<SceneEntitySpatialProfile>());
    Task SaveShotStagingAsync(string workspaceId, SceneShotStaging staging, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Spatial shot stagings are not supported by this store.");
    Task<IReadOnlyList<SceneShotStaging>> ReadShotStagingsAsync(string workspaceId, string? shotId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SceneShotStaging>>(Array.Empty<SceneShotStaging>());
    /// <summary>Retrieves current or historical facts by entity ID or exact name mentioned in a question.</summary>
    Task<SceneQueryResult> QueryAsync(string workspaceId, SceneQuery query, CancellationToken cancellationToken = default);
}

/// <summary>A scene workspace and its append-only fact history.</summary>
public sealed record SceneWorkspace(string Id, string Name, DateTimeOffset CreatedAt,
    IReadOnlyList<SceneEntity> Entities, IReadOnlyList<SceneFact> History,
    IReadOnlyList<ScenePromptRecord>? Prompts = null, SceneWorkspaceConnection? Connection = null, IReadOnlyList<string>? DeletedShotIds = null);
/// <summary>A stable identity with a human-maintained type.</summary>
public sealed record SceneEntity(string Id, string Name, string Kind, SceneStudioBinding? Studio = null, long? CreatedAtSequence = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Anatomy = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? AnatomySource = null);
public sealed record SceneAnatomyObservation(string EntityId, string Description, string Source);
/// <summary>An explicit state change; sequence is entry order, not inferred story time.</summary>
public sealed record SceneFact(long Sequence, string EntityId, string Property, string Value, string Note, DateTimeOffset RecordedAt,
    string? RelatedEntityId = null, bool Removed = false, string? PromptId = null,
    bool IsEvent = false, IReadOnlyList<string>? ParticipantIds = null, string? EventMode = null);
/// <summary>Supply EntityId or mention an entity's exact name in Question. AtSequence is optional.</summary>
public sealed record SceneQuery(string? EntityId = null, string? Question = null, long? AtSequence = null);
/// <summary>Grounded retrieval result, including the source changes for each returned property.</summary>
public sealed record SceneQueryResult(string WorkspaceId, long AtSequence, string Status, string Answer,
    IReadOnlyList<SceneEntity> Matches, IReadOnlyList<SceneFact> Facts, IReadOnlyList<SceneFact>? Events = null, IReadOnlyList<SceneTimedEventMatch>? TimedEvents = null);

/// <summary>Shared tool identity, so agents need not reference the tool implementation assembly.</summary>
public static class SceneMemoryTool
{
    /// <summary>Host and agent tool actor type name.</summary>
    public const string TypeName = "SceneMemoryQueryTool";
}
