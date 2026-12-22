using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Rag;
using AgctorSDK.Extensions.Rag.Providers;
using Microsoft.Extensions.Options;
using AgctorSDK.Core.Retrieval;
using AgctorSDK.Host.Services.Coding;
using Microsoft.Extensions.Configuration;
using Moq;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class CodingRagRouterTests
{
    private readonly Mock<IRagProviderAdapterFactory> _factory = new();
    private readonly Mock<IRagProviderAdapter> _adapter = new();
    private readonly CodingRagRouter _router;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Broad_questions_expand_source_coverage_without_growing_the_excerpt_budget(bool graph)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
            config["Agctor:Coding:Root"] = root.FullName;
            var project = root.CreateSubdirectory("demo");
            for (int i = 0; i < 15; i++)
                File.WriteAllText(Path.Combine(project.FullName, $"Order{i}.cs"), new string(' ', 1500) + $"\nclass Order{i} {{ OrderLedger ledger; }}");
            var clients = Mock.Of<IHttpClientFactory>();
            var options = Mock.Of<IOptionsMonitor<RagOptions>>(o => o.CurrentValue == new RagOptions());
            _factory.Setup(f => f.CreateProvider(RagProviderIds.GraphRagZero))
                .Returns(new GraphRagZeroProviderAdapter(options, clients));
            using var search = new CodingRetrieval(new SourceIndex(), clients, config, graph ? _factory.Object : null);
            var workspace = new CodingWorkspace(config);
            Task<SourceContext> Find(string text) => search.SearchProjectsAsync(workspace, Request(text), text, default, null);
            var exact = await Find("Find Order2.cs");
            Assert.Equal(6, exact.Hits.Length);
            Assert.Equal("Order2.cs", exact.Hits[0].Path);
            var broad = await Find("Trace the OrderLedger architecture across the codebase");
            Assert.Contains(graph ? "GraphRAGZero · shared terms" : "CodeGraph fallback", broad.Ranking);
            Assert.All(broad.Hits, hit => Assert.Contains("OrderLedger", hit.Excerpt));
            Assert.Equal(12, broad.Hits.Select(h => h.Path).Distinct().Count());
            Assert.True(broad.Hits.Sum(h => h.Excerpt.Length) <= 10800);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_retrieval_is_bounded_and_only_accepts_authorized_turns(bool offline)
    {
        var provider = new Mock<IRetrievalProvider<RagPassageQuery, RagQueryResult>>();
        provider.SetupGet(p => p.ProviderId).Returns("Other provider");
        provider.Setup(p => p.QueryAsync(It.IsAny<RagPassageQuery>(), It.IsAny<CancellationToken>()))
            .Returns<RagPassageQuery, CancellationToken>((query, _) =>
            {
                if (offline) throw new HttpRequestException();
                return Task.FromResult(new RagQueryResult([
                    new("untrusted", SourcePath: "foreign"), new("untrusted", SourcePath: "9"), new("untrusted", SourcePath: "9")]));
            });
        var state = new CodingState(new("demo", false, "Find my decision", "test", "id"));
        var candidates = Enumerable.Range(0, 10).Select(i =>
            (i.ToString(), new CodingTurn("question " + i, new string('س', 2000)))).ToList();
        await new CodingMemory(provider.Object).RecallAsync(state, candidates, default);
        var turns = state.Recall!.Turns;
        Assert.Equal(6, turns.Length);
        Assert.Equal("0", turns.Last().Id);
        Assert.Equal(!offline, turns.Any(t => t.Id == "9"));
        Assert.DoesNotContain(turns, t => t.Id == "foreign");
        Assert.All(state.History, t => Assert.DoesNotContain("untrusted", t.Assistant));
        Assert.True(turns.Sum(t => t.Tokens) <= CodingMemory.TokenBudget);
    }

    public CodingRagRouterTests()
    {
        var mappings = new Dictionary<string, string?>();
        foreach (var id in RagProviderIds.All.Where(p => p != RagProviderIds.None))
            mappings["Agctor:Coding:RagCollections:demo:" + id] = "approved";
        _factory.Setup(f => f.IsProviderAvailable(It.IsAny<string>())).Returns(true);
        _factory.Setup(f => f.CreateProvider(It.IsAny<string>())).Returns(_adapter.Object);
        _adapter.Setup(a => a.GetHealthAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new RagHealthResult(RagHealthStatus.Healthy, "ok"));
        _router = new(new ConfigurationBuilder().AddInMemoryCollection(mappings).Build(), _factory.Object);
    }

    private static CodingRequest Request(string goal) => new("demo", false, goal, null, "request");

    [Theory]
    [InlineData("Find SubmitOrder in Orders.cs", "CodeGraph", null)]
    [InlineData("Improve signup validation", "CodeGraph hybrid", null)]
    [InlineData("We should add full screen button to Mermaid diagram renderer in the coding chat system.", "CodeGraph hybrid", null)]
    [InlineData("Draw a Mermaid diagram of the architecture", "GraphRAGZero", null)]
    [InlineData("Trace dependencies of Orders.cs", "GraphRAGZero", null)]
    [InlineData("What changed in checkout?", "GraphRAGZero", "Graphiti")]
    [InlineData("Explain our previous decisions", "GraphRAGZero", "Cognee")]
    [InlineData("Compare the implementation with the docs", "GraphRAGZero", "LightRAG")]
    public void Chooses_a_purpose_specific_route(string goal, string source, string? memory)
    {
        var route = _router.Decide(Request(goal));
        Assert.Equal(source, route.Source);
        Assert.Equal(memory, route.Memory);
        _factory.Verify(f => f.CreateProvider(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Memory_receives_only_the_goal_and_authorized_collection_and_fails_open_to_live_code()
    {
        var input = Request("What changed in checkout?");
        var route = _router.Decide(input);
        _adapter.Setup(a => a.QueryAsync(new RagQueryRequest(input.Goal, "approved", 3), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RagQueryResult([new(new string('x', 900), SourcePath: "issue")]));
        var result = await _router.RetrieveMemoryAsync(input, route, default);
        Assert.Equal(800, Assert.Single(result.Evidence).Text.Length);
        _factory.Verify(f => f.CreateProvider("Graphiti"), Times.Once);
        var other = input with { Project = "other" };
        Assert.Null(_router.Decide(other).Memory);
        Assert.Empty((await _router.RetrieveMemoryAsync(other, route, default)).Evidence);
        Assert.Null(_router.Decide(input with { Projects = ["demo", "other"] }).Memory);
        _adapter.Setup(a => a.GetHealthAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException());
        Assert.Contains("live source only", (await _router.RetrieveMemoryAsync(input, route, default)).Status);
    }
}
