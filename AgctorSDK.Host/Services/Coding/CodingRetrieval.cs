using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Ollama;

namespace AgctorSDK.Host.Services.Coding;

/// <summary>Optional dense reranking only touches the best sparse candidates, in one local batch.</summary>
public sealed class CodingRetrieval(SourceIndex index, IHttpClientFactory clients, IConfiguration config)
{

    public Task<SourceContext> RefreshAsync(string root, string goal, CancellationToken ct) =>
        index.SearchAsync(root, goal, ct);

    public async Task<SourceContext> SearchProjectsAsync(CodingWorkspace workspace, CodingRequest input, string goal,
        CancellationToken ct, string? serverUrl)
    {
        if (!input.Multi) return await SearchAsync(workspace.Project(input.Project), goal, ct, serverUrl);
        var names = input.ProjectNames;
        var model = config["Agctor:Coding:EmbeddingModel"];
        var dense = !string.IsNullOrWhiteSpace(model) && names.Length <= 18;
        var perProject = Math.Max(1, (int)Math.Ceiling((dense ? 18d : 6d) / names.Length));
        var contexts = new List<SourceContext>();
        foreach (var name in names)
        {
            var context = await index.SearchAsync(workspace.Project(name), goal, ct, perProject);
            var hits = context.Hits.Select(h => h with
            {
                Path = name + "/" + h.Path,
                Related = h.Related.Select(p => name + "/" + p).ToArray(),
                Excerpt = h.Excerpt.TakeText(10800 / Math.Max(6, names.Length))
            }).ToArray();
            contexts.Add(context with { Hits = hits });
        }
        // Interleave ranks so every non-empty project contributes, including identically named files.
        var candidates = Enumerable.Range(0, perProject)
            .SelectMany(i => contexts.Where(c => c.Hits.Length > i).Select(c => c.Hits[i]))
            .Take(Math.Max(dense ? 18 : 6, names.Length)).ToArray();
        var result = new SourceContext(contexts.Sum(c => c.Files), contexts.Sum(c => c.Vectors),
            contexts.Sum(c => c.Links), contexts.Sum(c => c.Reused), contexts.Any(c => c.Limited), candidates);
        return dense ? await RankAsync(result, model!, goal, ct, serverUrl, true) : result;
    }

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
            using var client = clients.CreateClient("Coding");
            var input = context.Hits.Select(h => h.Path + "\n" + h.Excerpt).Prepend(goal).ToArray();
            using var response = await client.PostAsJsonAsync((serverUrl ?? OllamaRuntimeConfiguration.GetOllamaApiUrl()).TrimEnd('/') + "/api/embed",
                new { model, input, keep_alive = 0 }, deadline.Token);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
            var vectors = body.GetProperty("embeddings").Deserialize<float[][]>();
            if (vectors?.Length != input.Length || vectors.Any(v => v == null || v.Length == 0 || v.Length != vectors[0].Length))
                throw new JsonException("Incomplete vector batch.");
            // Reciprocal rank fusion keeps an exact name match competitive with a semantic hit.
            var hits = context.Hits.Select((hit, i) => (hit, i, score: Cosine(vectors[0], vectors[i + 1])))
                .OrderByDescending(x => x.score)
                .Select((x, rank) => (x.hit, score: 1d / (6 + x.i) + 1d / (6 + rank)))
                .OrderByDescending(x => x.score).Select(x => x.hit);
            return context with { Hits = Pick(hits), Ranking = "Sparse + " + model };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or JsonException or OperationCanceledException or KeyNotFoundException or InvalidOperationException)
        {
            return context with { Hits = Pick(context.Hits), Ranking = "Embedding unavailable. Used sparse ranking" };
        }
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
