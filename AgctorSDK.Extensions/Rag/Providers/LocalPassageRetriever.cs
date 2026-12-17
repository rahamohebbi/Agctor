using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Rag;
using AgctorSDK.Core.Retrieval;

namespace AgctorSDK.Extensions.Rag.Providers;

/// <summary>Query-local GraphRAGZero ranking. No persistence, model call or network access.</summary>
public sealed class LocalPassageRetriever : IRetrievalProvider<RagPassageQuery, RagQueryResult>
{
    public string ProviderId => RagProviderIds.GraphRagZero;
    public Task<RagHealthResult> GetHealthAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new RagHealthResult(RagHealthStatus.Healthy, "Local passage ranking"));

    public Task<RagQueryResult> QueryAsync(RagPassageQuery request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var hits = request.Passages.Select((chunk, i) => new SourceHit($"@{i}", i, "", chunk.Text, [])).ToArray();
        var selected = TopicGraph.Select(hits, request.Query, Math.Clamp(request.TopK, 0, hits.Length),
            null, true, cancellationToken);
        return Task.FromResult(new RagQueryResult(selected.Select(item =>
            request.Passages[item.Hit.Line] with { Score = item.Score }).ToArray()));
    }
}
