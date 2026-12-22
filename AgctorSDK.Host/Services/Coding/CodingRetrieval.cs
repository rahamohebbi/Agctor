using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using AgctorSDK.Core.Rag;
using AgctorSDK.Extensions.Rag.Providers;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Ollama;

namespace AgctorSDK.Host.Services.Coding;

/// <summary>Executes the source route and preserves a bounded share of results for each attached project.</summary>
public sealed class CodingRetrieval(SourceIndex index, IHttpClientFactory clients, IConfiguration config,
    IRagProviderAdapterFactory? providers = null) : IDisposable
{
    // Keep only fingerprints and validated vectors. Never mix model or endpoint
    // results, even if the two Ollama servers expose the same tag.
    private readonly MemoryCache _vectors = new(new MemoryCacheOptions { SizeLimit = 4 * 1024 * 1024 });
    public void Dispose() => _vectors.Dispose();

    public CodingRagRouter Router { get; } = new(config, providers);

    public async Task<SourceContext> RetrieveAsync(CodingWorkspace workspace, CodingRequest input,
        CodingRoute route, string query, CancellationToken ct, string? serverUrl)
    {
        var hybrid = route.Source == CodingRagRouter.Hybrid;
        var model = config["Agctor:Coding:EmbeddingModel"];
        var dense = hybrid && !string.IsNullOrWhiteSpace(model) && input.ProjectNames.Length <= 18;
        GraphRagZeroProviderAdapter? graph = null;
        try
        {
            if (route.Source == RagProviderIds.GraphRagZero && providers?.IsProviderAvailable(route.Source) == true)
                graph = providers.CreateProvider(route.Source) as GraphRagZeroProviderAdapter;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            // Optional graph providers must not block the built-in source lookup.
        }
        var names = input.ProjectNames;
        // Explore more distinct files for architecture/review questions while keeping the
        // same total excerpt budget as six full chunks. Exact lookups retain full chunks.
        var breadth = route.Source == RagProviderIds.GraphRagZero ? 12 : 6;
        int count = Math.Max(dense ? 18 : breadth, names.Length);
        int perProject = (int)Math.Ceiling((double)count / names.Length);
        var contexts = new List<SourceContext>();
        foreach (var name in names)
        {
            var root = workspace.Project(name);
            SourceContext? context = null;
            if (graph != null)
            {
                var snapshot = await index.SnapshotAsync(root, ct);
                try
                {
                    var ranked = await graph.SearchSourceAsync(snapshot, query, perProject, ct);
                    if (ranked.Hits.Length > 0) context = ranked;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
                {
                    graph = null;
                }
            }
            if (context == null)
            {
                var direct = await index.SearchAsync(root, query, ct, perProject, CodingRagRouter.TargetsUiChange(input, null));
                context = direct with { Ranking = hybrid ? "CodeGraph · terms and file links"
                    : route.Source == CodingRagRouter.Direct ? "CodeGraph · exact lookup"
                    : "GraphRAGZero unavailable or no matches · CodeGraph fallback" };
            }
            if (input.Multi)
                context = context with { Hits = context.Hits.Select(hit => hit with
                {
                    Path = name + "/" + hit.Path,
                    Related = hit.Related.Select(p => name + "/" + p).ToArray(),
                    Excerpt = hit.Excerpt.TakeText(10800 / Math.Max(6, names.Length))
                }).ToArray() };
            contexts.Add(context);
        }
        // Interleave ranks so every attached project has a chance to contribute.
        var hits = Enumerable.Range(0, perProject)
            .SelectMany(i => contexts.Where(c => c.Hits.Length > i).Select(c => c.Hits[i])).Take(count).ToArray();
        var combined = new SourceContext(contexts.Sum(c => c.Files), contexts.Sum(c => c.Vectors), contexts.Sum(c => c.Links),
            contexts.Sum(c => c.Reused), contexts.Any(c => c.Limited), hits,
            string.Join(" / ", contexts.Select(c => c.Ranking).Distinct()));
        if (dense) return await RankAsync(combined, model!, query, ct, serverUrl, input.Multi);
        if (breadth <= 6 || hits.Length <= 6) return combined;
        var cap = 10800 / hits.Length;
        // Preserve a named symbol even when it is near the end of a matched chunk.
        return combined with
        {
            Hits = hits.Select(h =>
            {
                var window = CodingModel.SourceWindow(h.Excerpt, new(h.Path, input.Goal), null, cap);
                return h with { Excerpt = window.Text!, Line = h.Line + window.Line - 1 };
            }).ToArray()
        };
    }


    public Task<SourceContext> RefreshAsync(string root, string goal, CancellationToken ct) =>
        index.SearchAsync(root, goal, ct);

    public Task<SourceContext> SearchProjectsAsync(CodingWorkspace workspace, CodingRequest input, string goal,
        CancellationToken ct, string? serverUrl) =>
        RetrieveAsync(workspace, input, Router.Decide(input), goal, ct, serverUrl);

    public async Task<SourceContext> SearchAsync(string root, string goal, CancellationToken ct, string? serverUrl = null)
    {
        var model = config["Agctor:Coding:EmbeddingModel"];
        if (string.IsNullOrWhiteSpace(model)) return await RefreshAsync(root, goal, ct);
        var context = await index.SearchAsync(root, goal, ct, 18);
        return await RankAsync(context, model, goal, ct, serverUrl, false);
    }

    private async Task<SourceContext> RankAsync(SourceContext context, string model, string goal, CancellationToken ct,
        string? serverUrl, bool multi)
    {
        if (context.Hits.Length < 2) return context;
        SourceHit[] Pick(IEnumerable<SourceHit> ranked)
        {
            if (!multi) return ranked.Take(6).ToArray();
            var hits = ranked.ToArray();
            var first = hits.DistinctBy(h => h.Path.Split('/')[0]).ToArray();
            return first.Concat(hits.Except(first).Take(Math.Max(0, 6 - first.Length))).ToArray();
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var input = context.Hits.Select(h => h.Path + "\n" + h.Excerpt).Prepend(goal).ToArray();
            var endpoint = (serverUrl ?? OllamaRuntimeConfiguration.GetOllamaApiUrl()).TrimEnd('/') + "/api/embed";
            var vectors = await VectorsAsync(endpoint, model, input, deadline.Token);
            // Reciprocal rank fusion keeps an exact name match competitive with a semantic hit.
            var hits = context.Hits.Select((hit, i) => (hit, i, score: Cosine(vectors[0], vectors[i + 1])))
                .OrderByDescending(x => x.score)
                .Select((x, rank) => (x.hit, score: 1d / (6 + x.i) + 1d / (6 + rank)))
                .OrderByDescending(x => x.score).Select(x => x.hit);
            return context with { Hits = Pick(hits), Ranking = "Sparse + " + model };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or JsonException or OperationCanceledException or KeyNotFoundException or InvalidOperationException)
        {
            return context with { Hits = Pick(context.Hits), Ranking = "Embedding unavailable. Used sparse ranking" };
        }
    }

    private async Task<float[][]> VectorsAsync(string endpoint, string model, string[] input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var keys = input.Select(text => (endpoint, model, Hash: SourceFiles.Hash(text))).ToArray();
        var vectors = new float[input.Length][];
        var missing = new List<int>();
        for (int i = 0; i < input.Length; i++)
        {
            if (_vectors.TryGetValue(keys[i], out float[]? vector) && vector != null) vectors[i] = vector;
            else missing.Add(i);
        }
        if (missing.Count == 0) return vectors;

        using var client = clients.CreateClient("Coding");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new { model, input = missing.Select(i => input[i]).ToArray(), keep_alive = 0 })
        };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(6 * 1024 * 1024, ct);
        using var body = await response.Content.ReadFromJsonAsync<JsonDocument>(ct);
        if (body == null || !body.RootElement.TryGetProperty("embeddings", out var batch) ||
            batch.ValueKind != JsonValueKind.Array || batch.GetArrayLength() != missing.Count)
            throw new JsonException("Incomplete embedding batch.");
        for (int n = 0; n < missing.Count; n++)
        {
            var row = batch[n];
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() is < 1 or > 16384)
                throw new JsonException("Unsupported embedding size.");
            var vector = row.Deserialize<float[]>()!;
            if (vector.Any(v => !float.IsFinite(v)) || vector.All(v => v == 0))
                throw new JsonException("Invalid embedding.");
            vectors[missing[n]] = vector;
        }
        // A tag may have been repointed to a different embedding model.
        if (vectors.Any(v => v.Length != vectors[0].Length))
        {
            foreach (var key in keys) _vectors.Remove(key);
            throw new JsonException("Embedding dimensions changed.");
        }
        foreach (var i in missing)
            _vectors.Set(keys[i], vectors[i], new MemoryCacheEntryOptions()
                .SetSize(256L + vectors[i].Length * sizeof(float)).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
        return vectors;
    }

    private static double Cosine(float[] a, float[] b)
    {
        double dot = 0, x = 0, y = 0;
        for (int i = 0; i < a.Length; i++)
        {
            dot += (double)a[i] * b[i];
            x += (double)a[i] * a[i];
            y += (double)b[i] * b[i];
        }
        if (x == 0 || y == 0 || !double.IsFinite(dot)) throw new JsonException("Invalid vector.");
        return dot / Math.Sqrt(x * y);
    }
}
