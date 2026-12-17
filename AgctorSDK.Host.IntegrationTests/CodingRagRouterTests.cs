using AgctorSDK.Core.Rag;
using AgctorSDK.Host.Services.Coding;
using Microsoft.Extensions.Configuration;
using Moq;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class CodingRagRouterTests
{
    private readonly Mock<IRagProviderAdapterFactory> _factory = new();
    private readonly Mock<IRagProviderAdapter> _adapter = new();
    private readonly CodingRagRouter _router;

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
