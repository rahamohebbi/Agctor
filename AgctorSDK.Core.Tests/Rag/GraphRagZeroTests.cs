using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Rag;
using AgctorSDK.Extensions.DependencyInjection;
using AgctorSDK.Extensions.Rag.Providers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgctorSDK.Core.Tests.Rag;

public sealed class GraphRagZeroTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private ServiceProvider Build(Embeddings? handler = null)
    {
        var services = new ServiceCollection();
        services.AddAgctorRagProviders(configureOptions: o =>
        {
            o.DefaultProvider = "graphrag-zero";
            o.GraphRAGZero.DatabasePath = Path.Combine(_dir, "graph.db");
            if (handler != null) o.GraphRAGZero.EmbeddingModel = "local-test";
        });
        if (handler != null) services.AddHttpClient("GraphRAGZero").ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Collections_survive_restart_and_upserts_replace_only_the_named_source()
    {
        using (var services = Build())
        {
            var provider = services.GetRequiredService<IRagProviderAdapterFactory>().CreateDefaultProvider();
            Assert.Equal(RagProviderIds.GraphRagZero, provider.ProviderId);
            Assert.Equal(RagHealthStatus.Healthy, (await provider.GetHealthAsync()).Status);
            Assert.False((await provider.IngestAsync(new("no-local-path-read"))).Success);
            await provider.IngestAsync(new("guide", "one", "obsolete account"));
            await provider.IngestAsync(new("guide", "two", "other account"));
            await provider.IngestAsync(new("guide", "one", "updated account", new Dictionary<string,string>{{"id","1"}}));
        }
        using var restarted = Build();
        var graph = restarted.GetRequiredService<GraphRagZeroProviderAdapter>();
        var hit = Assert.Single((await graph.QueryAsync(new("account", "one"))).Chunks);
        Assert.Equal("updated account", hit.Text);
        Assert.Equal("1", hit.Metadata!["id"]);
        Assert.Equal("guide", hit.SourcePath);
        Assert.Empty((await graph.QueryAsync(new("account", null))).Chunks);
        Assert.Equal(2, (await graph.ListCollectionIdsAsync()).Count);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => graph.QueryAsync(new("account", "one"), new(true)));
    }

    [Fact]
    public async Task Graph_follows_a_shared_topic_and_a_code_link_beyond_the_direct_match()
    {
        using var services = Build();
        var graph = services.GetRequiredService<GraphRagZeroProviderAdapter>();
        await graph.IngestAsync(new("one", "docs", "checkout reconciliation"));
        await graph.IngestAsync(new("two", "docs", "reconciliation settlement"));
        await graph.IngestAsync(new("three", "docs", "unrelated"));
        var result = await graph.QueryAsync(new("checkout", "docs"));
        Assert.Equal(new[] { "one", "two" }, result.Chunks.Select(c => c.SourcePath));
        Assert.Single((await graph.QueryAsync(new("checkout", "docs", Mode: RagQueryMode.Vector))).Chunks);
        var snapshot = new SourceContext(2, 2, 1, 0, false, [
            new("one", 1, "", "checkout", ["two"]), new("two", 1, "", "test", ["one"])]);
        Assert.Equal(2, (await graph.SearchSourceAsync(snapshot, "checkout", 2, default)).Hits.Length);
    }

    [Fact]
    public async Task Dense_search_reaches_outside_the_sparse_shortlist_and_caches_only_current_content()
    {
        var handler = new Embeddings();
        using var services = Build(handler);
        var graph = services.GetRequiredService<GraphRagZeroProviderAdapter>();
        var root = Directory.CreateDirectory(Path.Combine(_dir, "src")).FullName;
        for (int i = 0; i < 36; i++) File.WriteAllText(Path.Combine(root, $"Item{i}.cs"), "payment");
        var file = Path.Combine(root, "Settlement.cs");
        File.WriteAllText(file, "remittance");
        var index = new SourceIndex();
        Assert.DoesNotContain((await index.SearchAsync(root, "payment", default, 18)).Hits, h => h.Path == "Settlement.cs");
        async Task<SourceContext> Search() => await graph.SearchSourceAsync(
            await index.SnapshotAsync(root, default), "payment", 6, default);
        Assert.Equal("Settlement.cs", (await Search()).Hits.First().Path);
        Assert.Equal(38, handler.Inputs);
        await Search();
        Assert.Equal(39, handler.Inputs);
        File.WriteAllText(file, "updated remittance");
        await Search();
        Assert.Equal(41, handler.Inputs);
        File.Delete(file);
        Assert.DoesNotContain((await Search()).Hits, h => h.Path == "Settlement.cs");
        handler.Offline = true;
        Assert.Contains("fallback", (await Search()).Ranking);
    }

    private sealed class Embeddings : HttpMessageHandler
    {
        public int Inputs;
        public bool Offline;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("http://127.0.0.1:11434/api/embed", request.RequestUri!.AbsoluteUri);
            if (Offline) return new(HttpStatusCode.ServiceUnavailable);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var inputs = body.GetProperty("input").Deserialize<string[]>()!;
            Inputs += inputs.Length;
            var embeddings = inputs.Select(t => t == "payment" || t.Contains("remittance") ? new[] { 1, 0 } : new[] { 0, 1 });
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { embeddings }) };
        }
    }
}
