using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Coding;
using Microsoft.Extensions.Configuration;
using Moq;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class CodingReliabilityTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);

    private static IHttpClientFactory Clients(HttpMessageHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(c => c.CreateClient("Coding")).Returns(() => new HttpClient(handler, false));
        return factory.Object;
    }

    private static CodingState State() => new(new("project", false, "Explain", "stub", "request", Mode: "auto"))
    {
        Context = new(1, 1, 0, 0, false, [])
    };

    private sealed class Handler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        public List<int> Batches { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (payload.TryGetProperty("input", out var batch)) Batches.Add(batch.GetArrayLength());
            return respond(++Calls);
        }
    }

    [Fact]
    public void Coder_uses_the_named_symbol_even_when_search_returned_only_the_header()
    {
        var source = "// Header\n" + string.Concat(Enumerable.Repeat("// existing implementation\n", 850)) +
            "public void UpdateAgentStatus() {}\n";
        var hit = new SourceHit("worker.cs", 1, SourceFiles.Hash(source), "// Header", []);
        var window = CodingModel.SourceWindow(source, new("worker.cs", "Fix UpdateAgentStatus handling"), hit);
        Assert.True(window.Line > 1);
        Assert.Contains("UpdateAgentStatus", window.Text);
        Assert.True(window.Text!.Length <= 9500);
        Assert.Contains(window.Text, source);
        Assert.Equal(window.Line - 1, source[..source.IndexOf(window.Text, StringComparison.Ordinal)].Count(c => c == '\n'));
        Assert.Equal(("small", 1), CodingModel.SourceWindow("small", new("a.cs", "Add a method"), null));
    }

    [Fact]
    public async Task Embeddings_are_reused_only_for_matching_endpoint_model_and_content()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Agctor:Coding:EmbeddingModel"] = "first";
        File.WriteAllText(Path.Combine(root, "a.txt"), "quick");
        File.WriteAllText(Path.Combine(root, "b.txt"), "brown");
        var sizes = new[] { 3, 1, 1, 3, 3 };
        var handler = new Handler(i => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { embeddings = Enumerable.Repeat(new[] { 1f, 2f }, sizes[i - 1]) })
        });
        using var search = new CodingRetrieval(new SourceIndex(), Clients(handler), config);
        Task<SourceContext> Query(string query = "quick", string url = "http://local") =>
            search.SearchAsync(root, query, default, url);
        await Query();
        Assert.Contains("Sparse + first", (await Query()).Ranking);
        Assert.Equal(1, handler.Calls);
        await Query("different");
        File.WriteAllText(Path.Combine(root, "a.txt"), "a new line");
        await Query();
        await Query(url: "http://other");
        config["Agctor:Coding:EmbeddingModel"] = "other";
        await Query();
        Assert.Equal(sizes, handler.Batches.ToArray());
    }

    [Fact]
    public async Task Invalid_embedding_batches_do_not_poison_the_cache()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        config["Agctor:Coding:EmbeddingModel"] = "test";
        File.WriteAllText(Path.Combine(root, "a.txt"), "hello");
        File.WriteAllText(Path.Combine(root, "b.txt"), "world");
        var handler = new Handler(i => new(HttpStatusCode.OK) { Content = JsonContent.Create(new
        {
            embeddings = new[] { new[] { 1f }, new[] { 1f }, new[] { i == 1 ? 0f : 1f } }
        }) });
        using var search = new CodingRetrieval(new SourceIndex(), Clients(handler), config);
        Assert.Contains("unavailable", (await search.SearchAsync(root, "hello", default, "http://local")).Ranking);
        Assert.Contains("Sparse +", (await search.SearchAsync(root, "hello", default, "http://local")).Ranking);
        Assert.Equal(new[] { 3, 3 }, handler.Batches.ToArray());
    }

    [Fact]
    public async Task Temporary_model_failure_is_retried_once_and_client_errors_are_final()
    {
        var handler = new Handler(i => i == 1 ? new(HttpStatusCode.ServiceUnavailable) : new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { message = new { content = """{"intent":"answer","answer":"Ready"}""" } })
        });
        var model = new CodingModel(Clients(handler));
        Assert.Equal("Ready", (await model.DiscussAsync(State(), default)).Answer);
        Assert.Equal(2, handler.Calls);
        var permanent = new Handler(_ => new(HttpStatusCode.BadRequest));
        await Assert.ThrowsAsync<HttpRequestException>(() => new CodingModel(Clients(permanent)).DiscussAsync(State(), default));
        Assert.Equal(1, permanent.Calls);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("oversized")]
    [InlineData("interrupted")]
    public async Task Broken_streams_never_become_a_patch_or_replay_partial_text(string scenario)
    {
        var body = scenario switch
        {
            "invalid" => """{"message":{"content":42},"done":true}""",
            "oversized" => new string(' ', 520 * 1024),
            _ => """{"message":{"content":"partial"},"done":false}""" + "\n"
        };
        var handler = new Handler(_ => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/x-ndjson") });
        var model = new CodingModel(Clients(handler));
        var chunks = new List<string>();
        await Assert.ThrowsAsync<JsonException>(() => model.DraftAsync(State(), new("file.cs", "create"), null, chunks.Add, default));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(scenario == "interrupted" ? "partial" : "", string.Concat(chunks));
    }

    [Fact]
    public async Task Sidebar_omits_drafts_and_cancellation_cannot_interrupt_a_git_write()
    {
        var store = new SqliteAgentRunStore(Path.Combine(root, "runs.db"));
        var state = State();
        state.Output = "private-marker";
        var run = await store.CreateAsync(new AgentRun
        {
            Workflow = "coding", ScenarioId = "coding", WorkspaceId = "key", Phase = "Git",
            State = JsonSerializer.SerializeToElement(state, JsonSerializerOptions.Web)
        });
        var row = Assert.Single(store.ListCodingTurns(default));
        Assert.Equal(run.Id, row.ThreadId);
        Assert.DoesNotContain("private-marker", row.InputJson);
        Assert.Null(store.PollCodingTurn(run.Id, 1, default));
        Assert.Equal("project", store.PollCodingTurn(run.Id, 0, default)!.Value.Project);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CancelAsync(run.Id));
        Assert.Equal("queued", (await store.GetAsync(run.Id))!.Status);
    }
}
