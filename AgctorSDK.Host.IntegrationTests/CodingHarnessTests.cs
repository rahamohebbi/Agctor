using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Coding;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class CodingHarnessTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task Run_through_mailboxes_review_apply_verify_and_reopen()
    {
        var handler = new OllamaStub();
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            TestSandboxProvider.Register(builder, _dir, new TestSandboxProvider());
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:LLM:ServersPath"] = Path.Combine(_dir, "isolated", "profiles.json"),
                ["Agctor:Coding:Root"] = _dir, ["Agctor:Coding:StorePath"] = Path.Combine(_dir, "test.db")
            }));
            builder.ConfigureServices(services => services.AddHttpClient("Coding").ConfigurePrimaryHttpMessageHandler(() => handler));
        });
        using var client = app.CreateClient();
        var html = await client.GetStringAsync("/Dashboard/CodeGraph");
        Assert.DoesNotContain("cc-stages", html);
        Assert.Contains("cc-messages", html);
        Assert.Contains("cc-graph-dialog", html);
        Assert.Contains("cc-memory-graph", html);
        Assert.Contains("<agctor-source-graph", html);
        Assert.Contains("data-view=\"back\" aria-keyshortcuts=\"Escape\"", html);
        Assert.Contains("source-graph.js", html);
        Assert.Contains("source-graph.css", html);
        Assert.Contains("/api/coding/source-index", html);
        Assert.Contains("chat-diagrams.js", html);
        Assert.Contains("id=\"cc-live\" hidden", html);
        Assert.Contains("Pause animation", html);
        Assert.Contains("coding.js", html);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/coding")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        client.DefaultRequestHeaders.Add("Origin", "https://other.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/coding")).StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        var file = Path.Combine(_dir, "demo", "greet.py");
        var request = new CodingRequest("demo", true, "Create a greeting", "gemma4", Guid.NewGuid().ToString());
        var id = await Start(request);
        Assert.Equal(id, await Start(request));
        var review = await Wait(id, "waiting");
        Assert.Empty(review.ActiveCalls!);
        Assert.False(File.Exists(file));
        Assert.Equal("Review", review.Phase);
        Assert.Equal(3, handler.Calls);
        var decision = new { review.Revision, questionId = review.Question!.Id, choice = "apply" };
        var url = "/api/coding/runs/" + id + "/reply";
        (await client.PostAsJsonAsync(url, decision)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url, decision)).StatusCode);
        var verify = await Wait(id, "waiting");
        Assert.Equal("Verify", verify.Phase);
        Assert.Equal("print('hello')", File.ReadAllText(file));
        Assert.Equal(1, CodingState.Read(verify).Context!.Files);
        (await client.PostAsJsonAsync(url, new { verify.Revision, questionId = verify.Question!.Id, choice = "test" })).EnsureSuccessStatusCode();
        var done = await Wait(id, "completed");
        Assert.Contains("exited with code 0", done.Summary);

        var second = await Start(request with { Create = false, Goal = "Change greeting", Model = "qwen4:35b-a3b", RequestId = Guid.NewGuid().ToString() });
        var existing = await Wait(second, "waiting");
        Assert.Equal("hello", CodingState.Read(existing).Changes.Single().Edits.Single().Search);
        File.WriteAllText(file, "print('user edit')");
        (await client.PostAsJsonAsync("/api/coding/runs/" + second + "/reply",
            new { existing.Revision, questionId = existing.Question!.Id, choice = "apply" })).EnsureSuccessStatusCode();
        Assert.Contains("changed since review", (await Wait(second, "failed")).Summary);
        Assert.Equal("print('user edit')", File.ReadAllText(file));

        var third = await Start(request with { Create = false, Model = "qwen4:35b-a3b", RequestId = Guid.NewGuid().ToString() });
        await handler.ThirdPlan.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var working = await Wait(third, "running");
        Assert.Equal(2, working.ActiveCalls!.Count);
        var assignment = Assert.Single(working.ActiveCalls, c => c.Operation == "Plan");
        var generation = Assert.Single(working.ActiveCalls, c => c.ToKind == "llm");
        Assert.Equal(("Tech Lead", "Planner"), (assignment.From, assignment.To));
        Assert.Equal(("Planner", "Ollama", "Generate"), (generation.From, generation.To, generation.Operation));
        Assert.NotEqual(assignment.ExchangeId, generation.ExchangeId);
        var cancelUrl = "/api/coding/runs/" + third + "/cancel";
        (await client.PostAsJsonAsync(cancelUrl, new { })).EnsureSuccessStatusCode();
        Assert.Empty((await Wait(third, "cancelled")).ActiveCalls!);
        Assert.Equal("print('user edit')", File.ReadAllText(file));

        async Task<string> Start(CodingRequest input)
        {
            var response = await client.PostAsJsonAsync("/api/coding/runs", input);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
        }
        async Task<AgentRun> Wait(string runId, string status)
        {
            AgentRun? run = null;
            for (int i = 0; i < 150; i++)
            {
                var response = await client.GetFromJsonAsync<JsonElement>("/api/coding/runs/" + runId);
                run = response.GetProperty("run").Deserialize<AgentRun>(JsonSerializerOptions.Web)!;
                if (run.Status == status) return run;
                if (run.IsTerminal) break;
                await Task.Delay(60);
            }
            throw new Exception($"{run?.Phase} {run?.Status} {run?.Summary}");
        }
    }

    [Fact]
    public async Task Closing_coding_clients_preserves_the_active_call_and_the_eventual_approval()
    {
        var handler = new OllamaStub { HoldFirst = true };
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Coding:Root"] = _dir, ["Agctor:Coding:EmbeddingModel"] = ""
            }));
            builder.ConfigureServices(s => s.AddHttpClient("Coding").ConfigurePrimaryHttpMessageHandler(() => handler));
        });
        HttpClient Tab()
        {
            var client = app.CreateClient();
            client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
            return client;
        }
        var request = new CodingRequest("demo", true, "Create a greeting", "gemma4", Guid.NewGuid().ToString());
        string id;
        using (var first = Tab())
        {
            using var response = await first.PostAsJsonAsync("/api/coding/runs", request);
            response.EnsureSuccessStatusCode();
            id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await handler.FirstPlan.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var url = "/api/coding/runs/" + id;
        var history = url + "/conversation?project=demo";
        try
        {
            using var second = Tab();
            var home = await second.GetFromJsonAsync<JsonElement>("/api/coding");
            var row = Assert.Single(home.GetProperty("runs").EnumerateArray());
            Assert.Equal(id, row.GetProperty("id").GetString());
            Assert.Equal(request.RequestId, row.GetProperty("input").GetProperty("requestId").GetString());
            var turn = Assert.Single((await second.GetFromJsonAsync<JsonElement[]>(history))!);
            var revision = turn.GetProperty("revision").GetInt64();
            var resumed = await second.GetFromJsonAsync<JsonElement>($"{url}?compact=true&revision={revision}");
            var call = turn.GetProperty("activeCalls").EnumerateArray().Single(c => c.GetProperty("operation").GetString() == "Plan");
            Assert.Contains(resumed.GetProperty("activeCalls").EnumerateArray(), c =>
                c.GetProperty("exchangeId").GetString() == call.GetProperty("exchangeId").GetString() &&
                c.GetProperty("startedAt").GetString() == call.GetProperty("startedAt").GetString());
            Assert.Equal(1, handler.Calls);
        }
        finally { handler.Release.TrySetResult(); }

        // No open client or preview subscription while the agents finish planning and editing.
        var store = app.Services.GetRequiredService<CodingWorkspace>().Store;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while ((await store.GetAsync(id, deadline.Token))!.Status != "waiting")
            await Task.Delay(35, deadline.Token);
        using var returning = Tab();
        var review = Assert.Single((await returning.GetFromJsonAsync<JsonElement[]>(history))!);
        Assert.Equal(id, review.GetProperty("id").GetString());
        Assert.Equal("Review", review.GetProperty("phase").GetString());
        Assert.NotEmpty(review.GetProperty("question").GetProperty("choices").EnumerateArray());
        Assert.Single(review.GetProperty("state").GetProperty("changes").EnumerateArray());
        Assert.Equal(3, handler.Calls); // one intentional invalid plan, the corrected plan and one edit
        Assert.False(File.Exists(Path.Combine(_dir, "demo", "greet.py")));
    }

    private sealed class OllamaStub : HttpMessageHandler
    {
        public bool HoldFirst { get; init; }
        public readonly TaskCompletionSource FirstPlan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ThirdPlan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("/api/chat", request.RequestUri!.AbsolutePath);
            Assert.False(body.GetProperty("think").GetBoolean());
            Assert.Equal("object", body.GetProperty("format").GetProperty("type").GetString());
            int call = ++Calls;
            if (call == 1 && HoldFirst)
            {
                FirstPlan.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
            if (call == 6)
            {
                ThirdPlan.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            Assert.Equal(call <= 3 ? "gemma4" : "qwen4:35b-a3b", body.GetProperty("model").GetString());
            var content = call switch
            {
                1 => "invalid JSON",
                2 or 4 => """{"summary":"A greeting","files":[{"path":"greet.py","instruction":"Write greeting"}]}""",
                3 => """{"edits":[{"search":"","replace":"print('hello')"}]}""",
                _ => """{"edits":[{"search":"hello","replace":"hello again"}]}"""
            };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = new { content } }) };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dense_reranking_uses_one_bounded_batch_and_survives_unavailable_model(bool offline)
    {
        for (var i = 0; i < 30; i++)
            File.WriteAllText(Path.Combine(_dir, $"Item{i}.cs"), $"public class Item{i} {{}}");
        var handler = new EmbedStub(offline);
        var clients = new Moq.Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient("Coding")).Returns(() => new HttpClient(handler, false));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Agctor:Coding:EmbeddingModel"] = "nomic-embed-text" }).Build();
        var search = new CodingRetrieval(new SourceIndex(), clients.Object, config);
        var result = await search.SearchAsync(_dir, "Item5.cs", default);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(6, result.Hits.Length);
        Assert.Contains(offline ? "unavailable" : "nomic-embed-text", result.Ranking);
        Assert.Equal("Item5.cs", result.Hits[0].Path);
    }

    private sealed class EmbedStub(bool offline) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("/api/embed", request.RequestUri!.AbsolutePath);
            Assert.Equal(19, body.GetProperty("input").GetArrayLength());
            if (offline) return new(HttpStatusCode.NotFound);
            return new(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { embeddings = Enumerable.Repeat(new[] { 1f, 0f }, 19) }) };
        }
    }

    [Fact]
    public void Exact_edits_preserve_line_endings_and_reject_ambiguous_edits()
    {
        Assert.Equal("x\r\nz\r\n", CodingWorkspace.Render("x\r\ny\r\n", [new("y\n", "z\n")]));
        Assert.Throws<ArgumentException>(() => CodingWorkspace.Render("aaa", [new("aa", "b")]));
        Assert.Throws<ArgumentException>(() => CodingWorkspace.Render("abcd", [new("abc", "a"), new("bc", "x")]));
        Assert.Throws<ArgumentException>(() => CodingWorkspace.Check("Invalid.cs", "class {"));
    }
}
