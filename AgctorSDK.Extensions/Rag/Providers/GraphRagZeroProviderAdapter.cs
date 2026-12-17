using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Rag;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace AgctorSDK.Extensions.Rag.Providers;

/// <summary>AGCTOR's local topic graph. Document collections are durable. Code snapshots stay request-local.</summary>
public sealed class GraphRagZeroProviderAdapter(IOptionsMonitor<RagOptions> options, IHttpClientFactory clients)
    : IRagProviderAdapter, IRagCollectionCatalog
{
    public string ProviderId => RagProviderIds.GraphRagZero;
    private GraphRagZeroOptions Settings => options.CurrentValue.GraphRAGZero;
    private static string Collection(string? id) => string.IsNullOrWhiteSpace(id) ? "agctor" : id.Trim();

    private static SqliteConnection Open(GraphRagZeroOptions settings)
    {
        var path = Path.GetFullPath(settings.DatabasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, DefaultTimeout = 3 }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS documents (
                    collection TEXT NOT NULL, path TEXT NOT NULL, content TEXT NOT NULL, metadata TEXT,
                    PRIMARY KEY (collection, path));
                CREATE TABLE IF NOT EXISTS embeddings (key TEXT PRIMARY KEY, vector BLOB NOT NULL);
                """;
            cmd.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    public Task<RagHealthResult> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var db = Open(Settings);
            return Task.FromResult(new RagHealthResult(RagHealthStatus.Healthy,
                "Local topic graph ready. " + (string.IsNullOrWhiteSpace(Settings.EmbeddingModel)
                    ? "Using shared terms." : "Ollama embeddings enabled with term fallback.")));
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(new RagHealthResult(RagHealthStatus.Unavailable, "Cannot open the local graph database."));
        }
    }

    public Task<IReadOnlySet<string>> ListCollectionIdsAsync(CancellationToken cancellationToken = default)
    {
        using var db = Open(Settings);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT collection FROM documents";
        using var rows = cmd.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read()) { cancellationToken.ThrowIfCancellationRequested(); ids.Add(rows.GetString(0)); }
        return Task.FromResult<IReadOnlySet<string>>(ids);
    }

    public Task<RagIngestResult> IngestAsync(RagIngestRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Content) || string.IsNullOrWhiteSpace(request.SourcePath))
            return Task.FromResult(new RagIngestResult(false, "Supply a source name and document text."));
        using var db = Open(Settings);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO documents VALUES ($id, $path, $text, $metadata)";
        cmd.Parameters.AddWithValue("$id", Collection(request.CollectionId));
        cmd.Parameters.AddWithValue("$path", request.SourcePath);
        cmd.Parameters.AddWithValue("$text", request.Content);
        cmd.Parameters.AddWithValue("$metadata", JsonSerializer.Serialize(request.Metadata));
        cmd.ExecuteNonQuery();
        return Task.FromResult(new RagIngestResult(true, "Stored in the local topic graph.", request.SourcePath));
    }

    public async Task<RagQueryResult> QueryAsync(RagQueryRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Query)) return new([]);
        if (!string.IsNullOrWhiteSpace(request.FilterJson)) return new([], Error: "GraphRAGZero does not support metadata filters.");
        var hits = new List<SourceHit>();
        var metadata = new Dictionary<string, Dictionary<string, string>?>();
        using (var db = Open(Settings))
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT path, content, metadata FROM documents WHERE collection=$id ORDER BY path";
            cmd.Parameters.AddWithValue("$id", Collection(request.CollectionId));
            using var rows = cmd.ExecuteReader();
            int chars = 0;
            while (rows.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = rows.GetString(0);
                var text = rows.GetString(1);
                chars += text.Length;
                if (chars > 24_000_000 || metadata.Count >= 8000)
                    return new([], Error: "Collection too large for local retrieval. Split it into smaller collections.");
                metadata[path] = JsonSerializer.Deserialize<Dictionary<string, string>>(rows.GetString(2));
                for (int i = 0; i < text.Length;)
                {
                    int end = Math.Min(text.Length, i + 1800);
                    if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
                    hits.Add(new(path, 0, "", text[i..end], []));
                    i = end;
                }
            }
        }
        var result = await RankAsync(hits.ToArray(), request.Query, Math.Clamp(request.TopK, 1, 50),
            request.Mode != RagQueryMode.Vector, cancellationToken);
        return new(result.Rows.Select(r => new RagContextChunk(r.Hit.Excerpt, r.Score, r.Hit.Path, metadata[r.Hit.Path])).ToArray(),
            ProviderTraceId: result.Trace);
    }

    public async Task<SourceContext> SearchSourceAsync(SourceContext snapshot, string query, int limit, CancellationToken ct)
    {
        var result = await RankAsync(snapshot.Hits, query, Math.Clamp(limit, 1, 24), true, ct);
        return snapshot with
        {
            Hits = result.Rows.Select(r => r.Hit with { Related = r.Hit.Related.Take(5).ToArray() }).ToArray(),
            Ranking = result.Trace
        };
    }

    private async Task<((SourceHit Hit, double Score)[] Rows, string Trace)> RankAsync(
        SourceHit[] hits, string query, int limit, bool graph, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settings = Settings;
        float[][]? vectors = null;
        string trace = ProviderId + " · shared terms";
        if (hits.Length > 0 && !string.IsNullOrWhiteSpace(settings.EmbeddingModel))
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                vectors = await EmbedAsync(settings, hits, query, budget.Token);
                trace = ProviderId + " · " + settings.EmbeddingModel;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or JsonException
                or OperationCanceledException or InvalidDataException or SqliteException or IOException or UnauthorizedAccessException)
            {
                trace += " (embedding fallback)";
            }
        }
        return (TopicGraph.Select(hits, query, limit, vectors, graph, ct), trace);
    }

    // Persist completed batches, even when the first indexing pass exceeds the interactive budget.
    // Only content hashes and vectors are cached for code. Queries are never written to this cache.
    private async Task<float[][]> EmbedAsync(GraphRagZeroOptions settings, SourceHit[] hits, string query, CancellationToken ct)
    {
        if (settings.OllamaPort is < 1 or > 65535) throw new InvalidDataException("Invalid Ollama port.");
        using var client = clients.CreateClient("GraphRAGZero");
        var url = $"http://127.0.0.1:{settings.OllamaPort}/api/embed";
        using var db = Open(settings);
        using var read = db.CreateCommand();
        read.CommandText = "SELECT vector FROM embeddings WHERE key=$key";
        var key = read.Parameters.Add("$key", SqliteType.Text);
        var vectors = new float[hits.Length + 1][];
        var pending = new List<(int Index, string Text, string Key)> { (0, query, "") };
        for (int i = 0; i < hits.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var text = hits[i].Path + "\n" + hits[i].Excerpt;
            var hash = SourceFiles.Hash(url + "\n" + settings.EmbeddingModel + "\n" + text);
            key.Value = hash;
            if (read.ExecuteScalar() is byte[] data)
            {
                if ((long)data.Length * vectors.Length > 192_000_000)
                    throw new InvalidDataException("Collection too large for dense retrieval.");
                var cached = new float[data.Length / sizeof(float)];
                Buffer.BlockCopy(data, 0, cached, 0, cached.Length * sizeof(float));
                vectors[i + 1] = cached;
            }
            else pending.Add((i + 1, text, hash));
        }
        foreach (var batch in pending.Chunk(32))
        {
            using var response = await client.PostAsJsonAsync(url,
                new { model = settings.EmbeddingModel, input = batch.Select(x => x.Text) }, ct);
            response.EnsureSuccessStatusCode();
            var data = (await response.Content.ReadFromJsonAsync<EmbeddingResponse>(ct))?.Embeddings;
            if (data?.Length != batch.Length) throw new InvalidDataException("Invalid embedding batch.");
            using var transaction = db.BeginTransaction();
            using var write = db.CreateCommand();
            write.Transaction = transaction;
            write.CommandText = "INSERT OR REPLACE INTO embeddings VALUES ($key, $vector)";
            var id = write.Parameters.Add("$key", SqliteType.Text);
            var blob = write.Parameters.Add("$vector", SqliteType.Blob);
            for (int j = 0; j < data.Length; j++)
            {
                var vector = data[j];
                if (vector == null || vector.Length is 0 or > 8192) throw new InvalidDataException("Invalid vector.");
                if ((long)vector.Length * vectors.Length > 48_000_000)
                    throw new InvalidDataException("Collection too large for dense retrieval.");
                float length = MathF.Sqrt(TopicGraph.TensorDot(vector, vector));
                if (!float.IsFinite(length) || length <= 0) throw new InvalidDataException("Invalid vector.");
                for (int k = 0; k < vector.Length; k++) vector[k] /= length;
                vectors[batch[j].Index] = vector;
                if (batch[j].Index == 0) continue;
                id.Value = batch[j].Key;
                byte[] bytes = new byte[vector.Length * sizeof(float)];
                Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
                blob.Value = bytes;
                write.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        if (vectors.Any(v => v.Length != vectors[0].Length))
        {
            // A mutable model tag may point to a new embedding dimension. Invalidate only stale entries.
            using var expire = db.CreateCommand();
            expire.CommandText = "DELETE FROM embeddings WHERE key=$key";
            var stale = expire.Parameters.Add("$key", SqliteType.Text);
            using var transaction = db.BeginTransaction();
            expire.Transaction = transaction;
            for (int i = 0; i < hits.Length; i++)
            {
                if (vectors[i + 1].Length == vectors[0].Length) continue;
                stale.Value = SourceFiles.Hash(url + "\n" + settings.EmbeddingModel + "\n" + hits[i].Path + "\n" + hits[i].Excerpt);
                expire.ExecuteNonQuery();
            }
            transaction.Commit();
            throw new InvalidDataException("Embedding dimensions changed.");
        }
        return vectors;
    }

    private sealed record EmbeddingResponse(float[][] Embeddings);
}
