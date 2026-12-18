using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Coding;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class CodingConversationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task Chat_keeps_context_draws_diagrams_tracks_agents_and_reviews_changes_independently()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "demo")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "other"));
        var file = Path.Combine(project, "main.py");
        const string original = "name = 'Ada'\r\nprint(name)\r\n";
        File.WriteAllText(file, original);
        File.WriteAllText(Path.Combine(project, "README.md"), "Demo greeting application");
        var sandbox = new TestSandboxProvider();
        var stub = new Ollama();
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            TestSandboxProvider.Register(builder, _root, sandbox);
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Coding:Root"] = _root,
                ["Agctor:Rag:GraphRAGZero:DatabasePath"] = Path.Combine(_root, "memory.db"),
                ["Agctor:Coding:RagCollections:demo:GraphRAGZero"] = "demo-docs",
                ["Agctor:Coding:EmbeddingModel"] = ""
            }));
            builder.ConfigureServices(s => s.AddHttpClient("Coding").ConfigurePrimaryHttpMessageHandler(() => stub));
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        var home = await client.GetFromJsonAsync<JsonElement>("/api/coding");
        Assert.Equal(CodingModel.ContextWindow, home.GetProperty("contextWindow").GetInt32());
        Assert.Equal(new[] { "Vision", "RAG Router", "Indexer", "Discussion", "Planner", "Coder", "Reviewer", "Repository", "Tester", "Visual QA", "Browser Agent", "Visual Inspector" },
            home.GetProperty("team").EnumerateArray().Select(m => m.GetProperty("name").GetString()));
        Assert.Equal(6, home.GetProperty("historyLimit").GetInt32());
        var intro = await Send("What is this project about?");
        Assert.Equal(new ContextUsage("Discussion", CodingModel.ContextWindow, 3920, 176, false), CodingState.Read(intro).Usage);
        Assert.Equal("It greets Ada.", CodingState.Read(intro).Answer);
        Assert.Equal("GraphRAGZero", CodingState.Read(intro).Route!.Source);
        Assert.Contains("GraphRAGZero", CodingState.Read(intro).Retrieval);
        Assert.Contains("Demo greeting application", stub.Messages.Single());
        var compact = await client.GetFromJsonAsync<JsonElement>($"/api/coding/runs/{intro.Id}?compact=true");
        Assert.Equal("It greets Ada.", compact.GetProperty("run").GetProperty("state").GetProperty("answer").GetString());
        Assert.False(compact.GetProperty("run").GetProperty("state").TryGetProperty("history", out _));
        var snapshot = compact.GetProperty("run").GetProperty("state");
        Assert.Equal(3920, snapshot.GetProperty("usage").GetProperty("promptTokens").GetInt32());
        Assert.True(snapshot.GetProperty("historyTokens").GetProperty("latest").GetInt32() > 0);
        Assert.Empty(CodingState.Read(intro).Changes);
        var diagram = await Send("Draw a Mermaid diagram", intro.Id, "ask");
        Assert.Contains("It greets Ada.", stub.Messages.Last());
        var map = await client.GetFromJsonAsync<JsonElement>($"/api/coding/runs/{diagram.Id}/memory");
        Assert.Contains(map.GetProperty("links").EnumerateArray(), l => l.GetProperty("relation").GetString() == "Recent");
        Assert.Contains(map.GetProperty("nodes").EnumerateArray(), n => n.GetProperty("kind").GetString() == "source");
        Assert.DoesNotContain("Demo greeting application", map.ToString());
        Assert.Contains("```mermaid", CodingState.Read(diagram).Answer);
        var thread = await client.GetFromJsonAsync<JsonElement[]>($"/api/coding/runs/{diagram.Id}/conversation?project=demo");
        Assert.Equal(2, thread!.Length);
        Assert.Equal(intro.Id, thread[0].GetProperty("id").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/coding/runs/{diagram.Id}/conversation?project=other")).StatusCode);
        var graph = await client.GetFromJsonAsync<JsonElement>($"/api/coding/runs/{intro.Id}/graph");
        var routes = graph.GetProperty("events").EnumerateArray()
            .Where(e => e.TryGetProperty("route", out var route) && route.ValueKind == JsonValueKind.Object)
            .Select(e => e.GetProperty("route")).ToList();
        var outgoing = Assert.Single(routes.Where(r => r.GetProperty("to").GetString() == "Ollama"));
        var incoming = Assert.Single(routes.Where(r => r.GetProperty("from").GetString() == "Ollama"));
        Assert.Equal("Discussion", outgoing.GetProperty("from").GetString());
        Assert.Equal("Discussion", incoming.GetProperty("to").GetString());
        Assert.Equal("gemma4", outgoing.GetProperty("toDetail").GetString());
        Assert.Equal("gemma4", incoming.GetProperty("fromDetail").GetString());
        Assert.Equal(outgoing.GetProperty("exchangeId").GetString(), incoming.GetProperty("exchangeId").GetString());
        Assert.Equal("Discuss", outgoing.GetProperty("phase").GetString());
        Assert.True(incoming.GetProperty("durationMs").GetInt64() >= 0);
        Assert.Contains("3920 tokens in · 176 out", incoming.GetProperty("brief").GetString());
        Assert.DoesNotContain("Demo greeting application", outgoing.GetRawText());
        Assert.Contains(routes.Skip(routes.IndexOf(incoming) + 1),
            r => r.GetProperty("from").GetString() == "Discussion" && r.GetProperty("to").GetString() == "Tech Lead");
        Assert.Contains(graph.GetProperty("events").EnumerateArray(), e => e.GetProperty("agent").GetString() == "RAG Router");
        Assert.Contains(graph.GetProperty("graph").GetProperty("nodes").EnumerateArray(), n => n.GetProperty("id").GetString() == "Ollama");
        Assert.Contains(graph.GetProperty("events").EnumerateArray(), e => e.GetProperty("agent").GetString() == "Discussion");
        var draft = await Send("Change greeting", diagram.Id);
        Assert.Equal("proposed", CodingState.Read(draft).Disposition);
        // The last agent has its own window, independent of discussion and planning.
        Assert.Equal(new ContextUsage("Coder", CodingModel.ContextWindow, 3920, 176, false), CodingState.Read(draft).Usage);
        var restored = await client.GetFromJsonAsync<JsonElement[]>($"/api/coding/runs/{draft.Id}/conversation?project=demo");
        var saved = restored!.Last().GetProperty("state");
        Assert.Equal(1, saved.GetProperty("review").GetProperty("files").GetInt32());
        Assert.Equal("Coder", saved.GetProperty("usage").GetProperty("agent").GetString());
        Assert.True(saved.GetProperty("historyTokens").GetProperty("latest").GetInt32() >
            saved.GetProperty("historyTokens").GetProperty("older").GetInt32());
        Assert.Equal(original, File.ReadAllText(file));
        var check = await Send("Test draft", draft.Id, "draft", "waiting");
        Assert.Equal("Reviewer", CodingState.Read(check).Sandbox!.Agent);
        Assert.Empty(sandbox.Jobs);
        (await client.PostAsJsonAsync($"/api/coding/runs/{check.Id}/reply",
            new { check.Revision, questionId = check.Question!.Id, choice = "test" })).EnsureSuccessStatusCode();
        await Wait(check.Id, "completed");
        Assert.Contains("Charles", Assert.Single(sandbox.Jobs).Files["main.py"]);
        Assert.Equal(original, File.ReadAllText(file));
        Assert.Contains("Sandbox", await client.GetStringAsync($"/api/coding/runs/{check.Id}/graph"));
        int calls = stub.Messages.Count;
        var critique = await Send("Review this proposal", draft.Id, "review");
        Assert.Equal(calls + 1, stub.Messages.Count);
        Assert.Contains("Draft only", stub.Messages.Last());
        Assert.Equal("Reviewer", CodingState.Read(critique).Usage!.Agent);
        Assert.Contains("main.py", CodingState.Read(critique).Answer);
        Assert.Empty(CodingState.Read(critique).Changes);
        Assert.Equal(original, File.ReadAllText(file));
        var automatic = await Send("Review main.py", critique.Id);
        Assert.Equal("Critique", automatic.Phase);
        var reviewGraph = await client.GetStringAsync($"/api/coding/runs/{automatic.Id}/graph");
        Assert.Contains("Reviewer", reviewGraph);
        Assert.DoesNotContain("Coder", reviewGraph);
        Assert.DoesNotContain("Tester", reviewGraph);
        var question = await Send("Explain this proposal", draft.Id);
        Assert.Contains("Draft only", stub.Messages.Last());
        var merged = await Decide(draft, "merge");
        Assert.Equal("merged", CodingState.Read(merged).Disposition);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/coding/runs/{merged.Id}/retry",
            new { merged.Revision })).StatusCode);
        Assert.Equal("name = 'Charles'\r\nprint(name.upper())\r\n", File.ReadAllText(file));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/coding/runs/{draft.Id}/changes",
            new { draft.Revision, choice = "merge" })).StatusCode);
        var mergeGraph = await client.GetStringAsync($"/api/coding/runs/{draft.Id}/graph");
        Assert.Contains("Tech Lead", mergeGraph);
        Assert.DoesNotContain("Director", mergeGraph);
        var unit = await Send("Please run the unit tests for me", question.Id, expected: "waiting");
        var testGraph = await client.GetStringAsync($"/api/coding/runs/{unit.Id}/graph");
        Assert.Contains("Tech Lead", testGraph);
        Assert.Contains("Tester", testGraph);
        Assert.DoesNotContain("Reviewer", graph.GetRawText());
        Assert.DoesNotContain("Director", testGraph);
        Assert.Equal("unit", CodingState.Read(unit).Suite);
        Assert.Equal("python3 -m unittest discover", CodingState.Read(unit).Test);
        Assert.Null(CodingState.Read(unit).Output);
        (await client.PostAsJsonAsync($"/api/coding/runs/{unit.Id}/reply",
            new { unit.Revision, questionId = unit.Question!.Id, choice = "test" })).EnsureSuccessStatusCode();
        var executed = await Wait(unit.Id, "completed");
        Assert.Contains("exited with code 0", executed.Summary);
        var folder = Directory.CreateDirectory(Path.Combine(project, "tests", "integration")).FullName;
        File.WriteAllText(Path.Combine(folder, "test_greeting.py"), "import unittest\nclass Greeting(unittest.TestCase):\n    def test_ok(self): self.assertTrue(True)");
        var integration = await Send("Integration tests", executed.Id, "integration", "waiting");
        Assert.EndsWith("-s tests/integration", CodingState.Read(integration).Test);
        Assert.Null(CodingState.Read(integration).Usage);
        (await client.PostAsJsonAsync($"/api/coding/runs/{integration.Id}/reply",
            new { integration.Revision, questionId = integration.Question!.Id, choice = "test" })).EnsureSuccessStatusCode();
        Assert.Contains("fixture completed", CodingState.Read(await Wait(integration.Id, "completed")).Output);
        Assert.Equal(3, sandbox.Jobs.Count);
        Assert.Equal("tests/integration", Assert.Single(sandbox.Jobs[^1].Commands).Last());
        Assert.Contains("tests/integration/test_greeting.py", sandbox.Jobs[^1].Files.Keys);
        var reverted = await Decide(merged, "revert");
        Assert.Equal("reverted", CodingState.Read(reverted).Disposition);
        Assert.Equal(original, File.ReadAllText(file));
        var ignored = await Decide(await Send("Change greeting", integration.Id, "edit"), "ignore");
        Assert.Equal("ignored", CodingState.Read(ignored).Disposition);
        Assert.Equal(original, File.ReadAllText(file));
        var again = await Decide(await Send("Change greeting", ignored.Id, "edit"), "merge");
        File.WriteAllText(file, "my new work");
        Assert.Contains("changed since merge", (await Decide(again, "revert", "failed")).Summary);
        Assert.Equal("my new work", File.ReadAllText(file));

        var graphProvider = app.Services.GetRequiredService<AgctorSDK.Core.Rag.IRagProviderAdapterFactory>()
            .CreateProvider("GraphRAGZero");
        await graphProvider.IngestAsync(new("rules.md", "demo-docs", "Greeting conventions use name tags."));
        await graphProvider.IngestAsync(new("rules.md", "outside", "Greeting conventions outside-marker."));
        var memoryTurn = await Send("Explain the greeting conventions", mode: "ask");
        var memoryState = CodingState.Read(memoryTurn);
        Assert.Equal("GraphRAGZero", Assert.Single(memoryState.Evidence).Provider);
        Assert.Contains("Greeting conventions use name tags.", stub.Messages.Last());
        Assert.DoesNotContain("outside-marker", stub.Messages.Last());
        Assert.DoesNotContain(memoryState.Context!.Hits, hit => hit.Path == "rules.md");
        var compactMemory = await client.GetStringAsync($"/api/coding/runs/{memoryTurn.Id}?compact=true");
        Assert.Contains("memory excerpts", compactMemory);
        Assert.DoesNotContain("name tags", compactMemory);
        var knowledge = await client.GetStringAsync($"/api/coding/runs/{memoryTurn.Id}/memory");
        Assert.Contains("rules.md", knowledge);
        Assert.DoesNotContain("name tags", knowledge);
        Assert.DoesNotContain("outside-marker", knowledge);
        var prior = await Send("Preserve our zirconium design decision", mode: "ask");
        var head = prior;
        for (int i = 0; i < 7; i++) head = await Send("Show another example " + i, head.Id, "ask");
        var recall = CodingState.Read(await Send("What about zirconium?", head.Id, "ask"));
        Assert.Equal(8, recall.Recall!.Eligible);
        Assert.Equal(6, recall.History.Length);
        Assert.Contains(recall.Recall.Turns, t => t.Id == prior.Id && t.Reason == "relevant");
        Assert.Equal(head.Id, recall.Recall.Turns.Last().Id);
        Assert.Contains("Preserve our zirconium design decision", stub.Messages.Last());

        async Task<AgentRun> Send(string goal, string? parent = null, string mode = "auto", string expected = "completed")
        {
            var request = new CodingRequest("demo", false, goal, "gemma4", Guid.NewGuid().ToString(), Mode: mode, ParentId: parent);
            var response = await client.PostAsJsonAsync("/api/coding/runs", request);
            response.EnsureSuccessStatusCode();
            var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
            return await Wait(id!, expected);
        }
        async Task<AgentRun> Decide(AgentRun run, string choice, string status = "completed")
        {
            (await client.PostAsJsonAsync($"/api/coding/runs/{run.Id}/changes", new { run.Revision, choice })).EnsureSuccessStatusCode();
            return await Wait(run.Id, status);
        }
        async Task<AgentRun> Wait(string id, string status)
        {
            for (int i = 0; i < 300; i++)
            {
                var payload = await client.GetFromJsonAsync<JsonElement>("/api/coding/runs/" + id);
                var run = payload.GetProperty("run").Deserialize<AgentRun>(JsonSerializerOptions.Web)!;
                if (run.Status == status) return run;
                Assert.False(run.IsTerminal, run.Summary);
                await Task.Delay(40);
            }
            throw new TimeoutException(status);
        }
    }

    [Fact]
    public async Task Retry_replaces_a_turn_preserves_followups_and_refreshes_history_and_activity()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "demo")).FullName;
        File.WriteAllText(Path.Combine(project, "README.md"), "Demo greeting application");
        var stub = new Ollama();
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Coding:Root"] = _root, ["Agctor:Coding:EmbeddingModel"] = ""
            }));
            builder.ConfigureServices(s => s.AddHttpClient("Coding").ConfigurePrimaryHttpMessageHandler(() => stub));
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        async Task<AgentRun> Wait(string id)
        {
            for (var i = 0; i < 200; i++)
            {
                var payload = await client.GetFromJsonAsync<JsonElement>("/api/coding/runs/" + id);
                var run = payload.GetProperty("run").Deserialize<AgentRun>(JsonSerializerOptions.Web)!;
                if (run.IsTerminal)
                {
                    Assert.True(run.Status == "completed", run.Summary);
                    return run;
                }
                await Task.Delay(40);
            }
            throw new TimeoutException();
        }
        async Task<AgentRun> Send(string goal, string? parent = null)
        {
            var response = await client.PostAsJsonAsync("/api/coding/runs",
                new CodingRequest("demo", false, goal, "gemma4", Guid.NewGuid().ToString(), Mode: "ask", ParentId: parent));
            response.EnsureSuccessStatusCode();
            return await Wait((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
        }
        var first = await Send("Original question");
        var later = await Send("Follow-up", first.Id);
        var url = $"/api/coding/runs/{first.Id}/retry";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, new { first.Revision, goal = " " })).StatusCode);
        var edit = await client.PostAsJsonAsync(url, new { first.Revision, goal = "Draw a Mermaid diagram" });
        edit.EnsureSuccessStatusCode();
        var queued = (await edit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal(first.Id, queued.GetProperty("id").GetString());
        Assert.Equal(first.Revision + 1, queued.GetProperty("revision").GetInt64());
        Assert.Equal("queued", queued.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync(url, new { first.Revision })).StatusCode);
        var edited = await Wait(first.Id);
        Assert.Empty(CodingState.Read(edited).History);
        Assert.Contains("mermaid", CodingState.Read(edited).Answer);
        Assert.Equal(first.CreatedAt, edited.CreatedAt);
        var graph = await client.GetFromJsonAsync<JsonElement>($"/api/coding/runs/{first.Id}/graph");
        Assert.Equal("restarted", graph.GetProperty("events")[0].GetProperty("kind").GetString());
        Assert.All(graph.GetProperty("graph").GetProperty("edges").EnumerateArray(), e => Assert.Equal(1, e.GetProperty("count").GetInt32()));
        var restored = await client.GetFromJsonAsync<JsonElement[]>($"/api/coding/runs/{later.Id}/conversation?project=demo");
        Assert.Equal(new[] { first.Id, later.Id }, restored!.Select(r => r.GetProperty("id").GetString()));
        Assert.Equal("Draw a Mermaid diagram", restored![0].GetProperty("state").GetProperty("input").GetProperty("goal").GetString());
        Assert.Equal(later.Revision, restored[1].GetProperty("revision").GetInt64());
        (await client.PostAsJsonAsync($"/api/coding/runs/{later.Id}/retry", new { later.Revision })).EnsureSuccessStatusCode();
        var refreshed = CodingState.Read(await Wait(later.Id));
        Assert.Equal("Follow-up", refreshed.Input.Goal);
        Assert.Equal(first.Id, refreshed.ThreadId);
        Assert.Contains("mermaid", Assert.Single(refreshed.History).Assistant);
        var home = await client.GetFromJsonAsync<JsonElement>("/api/coding");
        Assert.Equal(new[] { later.Id, first.Id }, home.GetProperty("runs").EnumerateArray().Select(r => r.GetProperty("id").GetString()));
        Assert.Equal(4, stub.Messages.Count);
    }

    [Fact]
    public void Revert_checks_every_file_before_removing_created_files()
    {
        var input = new CodingRequest("demo", false, "Add files", "test", Guid.NewGuid().ToString());
        var state = new CodingState(input);
        foreach (var name in new[] { "hello.txt", "other.txt" })
            state.Changes.Add(new(name, null, [new Edit("", name)], "Text", AgctorSDK.CodeGraph.Workspace.SourceFiles.Hash(name), []));
        CodingWorkspace.Apply(_root, state);
        var first = Path.Combine(_root, "hello.txt");
        var second = Path.Combine(_root, "other.txt");
        File.WriteAllText(second, "mine");
        Assert.Throws<IOException>(() => CodingWorkspace.Apply(_root, state, true));
        Assert.True(File.Exists(first));
        File.WriteAllText(second, "other.txt");
        CodingWorkspace.Apply(_root, state, true);
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
    }

    private sealed class Ollama : HttpMessageHandler
    {
        public List<string> Messages { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal(CodingModel.ContextWindow, body.GetProperty("options").GetProperty("num_ctx").GetInt32());
            var input = body.GetProperty("messages")[1].GetProperty("content").GetString()!;
            Messages.Add(input);
            var goal = JsonDocument.Parse(input).RootElement.GetProperty("goal").GetString();
            var schema = body.GetProperty("format").GetProperty("properties");
            object result = schema.TryGetProperty("files", out _)
                ? new { summary = "Update greeting", files = new[] { new { path = "main.py", instruction = "Update name and print" } } }
                : schema.TryGetProperty("edits", out _)
                ? new { edits = new[] { new Edit("'Ada'", "'Charles'"), new Edit("print(name)", "print(name.upper())") } }
                : schema.TryGetProperty("findings", out _)
                ? new CodeCritique("main.py needs a test for the greeting.")
                : goal switch
                {
                    "Draw a Mermaid diagram" => new ChatDecision("answer", "```mermaid\nflowchart TD\n A --> B\n```"),
                    "Review main.py" => new ChatDecision("review", ""),
                    "Change greeting" => new ChatDecision("edit", ""),
                    "Please run the unit tests for me" => new ChatDecision("unit", ""),
                    _ => new ChatDecision("answer", "It greets Ada.")
                };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { prompt_eval_count = 3920, eval_count = 176, message = new { content = JsonSerializer.Serialize(result) } }) };
        }
    }
}
