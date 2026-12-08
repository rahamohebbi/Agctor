using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AgctorSDK.Core.SceneMemory;

public sealed partial class SqliteSceneMemoryStore
{
    private static readonly JsonSerializerOptions SpatialJson = new(JsonSerializerDefaults.Web);

    public async Task SaveSetBlueprintAsync(string workspaceId, SceneSetBlueprint blueprint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(blueprint);
        if (string.IsNullOrWhiteSpace(blueprint.LocationEntityId) || blueprint.WidthMeters <= 0 || blueprint.DepthMeters <= 0 || blueprint.HeightMeters <= 0)
            throw new ArgumentException("Valid locationEntityId and positive room dimensions are required.");

        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        await ReadAsync(connection, transaction, workspaceId, cancellationToken).ConfigureAwait(false);

        var normalized = blueprint with { WorkspaceId = workspaceId, UpdatedAt = DateTimeOffset.UtcNow };
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO scene_set_blueprints (workspace_id, location_entity_id, document)
            VALUES ($workspace, $location, $doc)
            ON CONFLICT(workspace_id, location_entity_id) DO UPDATE SET document = excluded.document
            """;
        cmd.Parameters.AddWithValue("$workspace", workspaceId);
        cmd.Parameters.AddWithValue("$location", normalized.LocationEntityId);
        cmd.Parameters.AddWithValue("$doc", JsonSerializer.Serialize(normalized, SpatialJson));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SceneSetBlueprint>> ReadSetBlueprintsAsync(string workspaceId, string? locationEntityId = null, CancellationToken cancellationToken = default)
    {
        await GetAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT document FROM scene_set_blueprints WHERE workspace_id = $workspace AND ($loc IS NULL OR location_entity_id = $loc) ORDER BY rowid DESC";
        cmd.Parameters.AddWithValue("$workspace", workspaceId);
        cmd.Parameters.AddWithValue("$loc", (object?)locationEntityId ?? DBNull.Value);
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<SceneSetBlueprint>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(JsonSerializer.Deserialize<SceneSetBlueprint>(reader.GetString(0), SpatialJson)!);
        return list;
    }

    public async Task SaveEntitySpatialProfileAsync(string workspaceId, SceneEntitySpatialProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.EntityId) || profile.WidthMeters <= 0 || profile.HeightMeters <= 0 || profile.DepthMeters <= 0)
            throw new ArgumentException("Valid entityId and positive physical dimensions are required.");

        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        await ReadAsync(connection, transaction, workspaceId, cancellationToken).ConfigureAwait(false);

        var normalized = profile with { WorkspaceId = workspaceId, UpdatedAt = DateTimeOffset.UtcNow };
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO scene_entity_spatial_profiles (workspace_id, entity_id, document)
            VALUES ($workspace, $entity, $doc)
            ON CONFLICT(workspace_id, entity_id) DO UPDATE SET document = excluded.document
            """;
        cmd.Parameters.AddWithValue("$workspace", workspaceId);
        cmd.Parameters.AddWithValue("$entity", normalized.EntityId);
        cmd.Parameters.AddWithValue("$doc", JsonSerializer.Serialize(normalized, SpatialJson));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SceneEntitySpatialProfile>> ReadEntitySpatialProfilesAsync(string workspaceId, string? entityId = null, CancellationToken cancellationToken = default)
    {
        await GetAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT document FROM scene_entity_spatial_profiles WHERE workspace_id = $workspace AND ($ent IS NULL OR entity_id = $ent) ORDER BY rowid";
        cmd.Parameters.AddWithValue("$workspace", workspaceId);
        cmd.Parameters.AddWithValue("$ent", (object?)entityId ?? DBNull.Value);
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<SceneEntitySpatialProfile>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(JsonSerializer.Deserialize<SceneEntitySpatialProfile>(reader.GetString(0), SpatialJson)!);
        return list;
    }

    public async Task SaveShotStagingAsync(string workspaceId, SceneShotStaging staging, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(staging);
        if (string.IsNullOrWhiteSpace(staging.ShotId) || string.IsNullOrWhiteSpace(staging.StageId))
            throw new ArgumentException("Valid shotId and stageId are required.");

        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        await ReadAsync(connection, transaction, workspaceId, cancellationToken).ConfigureAwait(false);

        var normalized = staging with { WorkspaceId = workspaceId, VerifiedAt = DateTimeOffset.UtcNow };
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO scene_shot_stagings (workspace_id, shot_id, document)
            VALUES ($workspace, $shot, $doc)
            ON CONFLICT(workspace_id, shot_id) DO UPDATE SET document = excluded.document
            """;
        cmd.Parameters.AddWithValue("$workspace", workspaceId);
        cmd.Parameters.AddWithValue("$shot", normalized.ShotId);
        cmd.Parameters.AddWithValue("$doc", JsonSerializer.Serialize(normalized, SpatialJson));
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<SceneShotStaging>> ReadShotStagingsAsync(string workspaceId, string? shotId = null, CancellationToken cancellationToken = default)
    {
        await GetAsync(workspaceId, cancellationToken).ConfigureAwait(false);
        using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT document FROM scene_shot_stagings WHERE workspace_id = $workspace AND ($shot IS NULL OR shot_id = $shot) ORDER BY rowid";
        cmd.Parameters.AddWithValue("$workspace", workspaceId);
        cmd.Parameters.AddWithValue("$shot", (object?)shotId ?? DBNull.Value);
        using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var list = new List<SceneShotStaging>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            list.Add(JsonSerializer.Deserialize<SceneShotStaging>(reader.GetString(0), SpatialJson)!);
        return list;
    }
}
