using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Ollama;

namespace AgctorSDK.Host.Services.Coding;

/// <summary>Optional dense reranking only touches the best sparse candidates, in one local batch.</summary>
public sealed class CodingRetrieval(SourceIndex index, IHttpClientFactory clients, IConfiguration config)
{

    public Task<SourceContext> RefreshAsync(string root, string goal, CancellationToken ct) =>
        index.SearchAsync(root, goal, ct);

    public async Task<SourceContext> SearchAsync(string root, string goal, CancellationToken ct, string? serverUrl = null)
    {
        var model = config["Agctor:Coding:EmbeddingModel"];
        if (string.IsNullOrWhiteSpace(model)) return await RefreshAsync(root, goal, ct);
        var context = await index.SearchAsync(root, goal, ct, 18);
        if (context.Hits.Length < 2) return context;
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
                .OrderByDescending(x => x.score).Take(6).Select(x => x.hit).ToArray();
            return context with { Hits = hits, Ranking = "Sparse + " + model };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or JsonException or OperationCanceledException or KeyNotFoundException or InvalidOperationException)
        {
            return context with { Hits = context.Hits.Take(6).ToArray(), Ranking = "Embedding unavailable. Used sparse ranking" };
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
