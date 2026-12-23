using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Coding;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class CodingProjectTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task Source_explorer_refreshes_without_a_chat_or_model_and_only_reports_metadata()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "sample")).FullName;
        File.WriteAllText(Path.Combine(project, "Order.cs"), "class Order { /* hidden-marker */ }");
        File.WriteAllText(Path.Combine(project, "secret.txt"), "Order");
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Coding:Root"] = _root, ["Agctor:Coding:StorePath"] = Path.Combine(_root, "chat.db")
            })));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        Task<HttpResponseMessage> Scan(string project, bool includeGraph = true) =>
            client.PostAsJsonAsync("/api/coding/source-index", new { project, includeGraph });
        var warm = await (await Scan("sample", false)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, warm.GetProperty("files").GetInt32());
        Assert.False(warm.TryGetProperty("paths", out _));
        Assert.False(warm.TryGetProperty("symbols", out _));
        Assert.True(warm.GetProperty("persisted").GetBoolean());
        File.WriteAllText(Path.Combine(project, "Consumer.cs"), "Order value;");
        var map = await (await Scan("sample")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, map.GetProperty("reused").GetInt32());
        Assert.Equal(2, map.GetProperty("paths").GetArrayLength());
        Assert.Equal(1, map.GetProperty("neighbors")[0][0].GetInt32());
        Assert.Equal(1, map.GetProperty("references")[0][0].GetInt32());
        Assert.Equal("Order", map.GetProperty("symbols")[1][0].GetString());
        Assert.DoesNotContain("hidden-marker", map.GetRawText());
        Assert.DoesNotContain(_root, map.GetRawText());
        Assert.Equal(HttpStatusCode.BadRequest, (await Scan("../sample")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Scan("missing")).StatusCode);
    }

    [Fact]
    public async Task Project_membership_persists_per_thread_and_scopes_retrieval_edits_and_history()
    {
        foreach (string name in new[] { "app", "api", "outside" })
        {
            Directory.CreateDirectory(Path.Combine(_root, name));
            File.WriteAllText(Path.Combine(_root, name, "README.md"), name + "-marker");
        }

        var stub = new Model();
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Coding:Root"] = _root, ["Agctor:Coding:EmbeddingModel"] = ""
            }));
            builder.ConfigureServices(s => s.AddHttpClient("Coding").ConfigurePrimaryHttpMessageHandler(() => stub));
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");

        var first = await Start(["app"], legacy: true);
        var independent = await Start(["app"]);
        var both = new[] { "app", "api" };
        await Select(first, both);
        Assert.Equal(both, await Selected(first));
        Assert.Equal(new[] { "app" }, await Selected(independent));
        using var secondClient = app.CreateClient();
        secondClient.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        var fromOtherClient = await secondClient.GetFromJsonAsync<JsonElement>("/api/coding");
        Assert.Equal(2, fromOtherClient.GetProperty("runs").EnumerateArray().Single(r =>
            r.GetProperty("id").GetString() == first.Id).GetProperty("selection").GetProperty("projects").GetArrayLength());

        // Another tab still showing the first turn cannot detach a project while a follow-up runs.
        stub.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = await Post(both, first.Id);
        pending.EnsureSuccessStatusCode();
        try
        {
            var change = await client.PostAsJsonAsync($"/api/coding/runs/{first.Id}/projects", new ChatProjects(["app"]));
            Assert.Equal(HttpStatusCode.Conflict, change.StatusCode);
        }
        finally { stub.Pause.SetResult(); }
        var combined = await Wait((await pending.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
        Assert.Equal(first.Id, CodingState.Read(combined).ThreadId);
        Assert.Contains("app/README.md", stub.Last);
        Assert.Contains("api/README.md", stub.Last);
        Assert.Contains("app-marker", stub.Last);
        Assert.Contains("api-marker", stub.Last);
        Assert.DoesNotContain("outside-marker", stub.Last);
        Assert.Contains("earlier reply", stub.Last);

        var draft = await Start(both, combined.Id, mode: "edit");
        Assert.Equal(2, CodingState.Read(draft).Changes.Count);
        await Select(draft, ["api"]);
        Assert.Equal(HttpStatusCode.Conflict, (await Change(draft, "merge")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/coding/runs/{draft.Id}/retry",
            new { draft.Revision })).StatusCode);
        Assert.Equal("app-marker", File.ReadAllText(Path.Combine(_root, "app", "README.md")));
        Assert.Equal(HttpStatusCode.Conflict, (await Post(both, draft.Id)).StatusCode);
        var next = await Start(["api"], draft.Id);
        Assert.Equal(first.Id, CodingState.Read(next).ThreadId);
        Assert.DoesNotContain("app-marker", stub.Last);
        Assert.DoesNotContain("earlier reply", stub.Last);
        Assert.Contains("api-marker", stub.Last);
        var memory = await client.GetStringAsync($"/api/coding/runs/{next.Id}/memory");
        Assert.DoesNotContain(combined.Id, memory);
        Assert.DoesNotContain(draft.Id, memory);
        Assert.DoesNotContain(independent.Id, memory);
        Assert.Contains(next.Id, memory);
        var history = await client.GetFromJsonAsync<JsonElement[]>($"/api/coding/runs/{next.Id}/conversation?project=api");
        Assert.Equal(new[] { first.Id, combined.Id, draft.Id, next.Id }, history!.Select(r => r.GetProperty("id").GetString()));
        Assert.Equal(new[] { "api" }, await Selected(first));
        Assert.Equal(new[] { "app" }, await Selected(independent));

        await Select(next, ["api", "app"]);
        (await Change(draft, "merge")).EnsureSuccessStatusCode();
        var merged = await Wait(draft.Id);
        foreach (var name in both)
            Assert.Equal(name + "-updated", File.ReadAllText(Path.Combine(_root, name, "README.md")));
        (await Change(merged, "revert")).EnsureSuccessStatusCode();
        await Wait(draft.Id);
        foreach (var name in both)
            Assert.Equal(name + "-marker", File.ReadAllText(Path.Combine(_root, name, "README.md")));

        foreach (var invalid in new[] { new[] { "../api" }, new[] { "app", "app" }, new[] { "missing" } })
        {
            var result = await client.PostAsJsonAsync($"/api/coding/runs/{next.Id}/projects", new ChatProjects(invalid));
            Assert.False(result.IsSuccessStatusCode);
        }
        Assert.Equal(new[] { "api", "app" }, await Selected(next));
        await Select(next, []);
        Assert.Empty(await Selected(next));
        Assert.Equal(HttpStatusCode.Conflict, (await Post(["api"], next.Id)).StatusCode);
        await Select(next, ["api"]);
        Assert.Equal(first.Id, CodingState.Read(await Start(["api"], next.Id)).ThreadId);

        Task<HttpResponseMessage> Post(string[] names, string? parent, string mode = "ask", bool legacy = false) =>
            client.PostAsJsonAsync("/api/coding/runs", new CodingRequest(names[0], false, "Review README.md",
                "demo", Guid.NewGuid().ToString(), Mode: mode, ParentId: parent, Projects: legacy ? null : names));
        async Task<AgentRun> Start(string[] names, string? parent = null, string mode = "ask", bool legacy = false)
        {
            var result = await Post(names, parent, mode, legacy);
            result.EnsureSuccessStatusCode();
            return await Wait((await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!);
        }
        async Task<AgentRun> Wait(string id)
        {
            for (var i = 0; i < 200; i++)
            {
                var response = await client.GetFromJsonAsync<JsonElement>("/api/coding/runs/" + id);
                var run = response.GetProperty("run").Deserialize<AgentRun>(JsonSerializerOptions.Web)!;
                if (run.IsTerminal)
                {
                    Assert.True(run.Status == "completed", run.Summary);
                    return run;
                }
                await Task.Delay(35);
            }
            throw new TimeoutException();
        }
        async Task Select(AgentRun run, string[] names) =>
            (await client.PostAsJsonAsync($"/api/coding/runs/{run.Id}/projects", new ChatProjects(names))).EnsureSuccessStatusCode();
        async Task<string[]> Selected(AgentRun run) =>
            (await client.GetFromJsonAsync<JsonElement>("/api/coding")).GetProperty("runs").EnumerateArray()
                .Single(r => r.GetProperty("id").GetString() == run.Id).GetProperty("selection").GetProperty("projects").Deserialize<string[]>()!;
        Task<HttpResponseMessage> Change(AgentRun run, string choice) =>
            client.PostAsJsonAsync($"/api/coding/runs/{run.Id}/changes", new { run.Revision, choice });
    }

    [Theory]
    [InlineData("outside/file.cs")]
    [InlineData("app/../outside/file.cs")]
    [InlineData("file.cs")]
    public void Multi_project_plans_cannot_escape_the_selection(string path)
    {
        var input = new CodingRequest("app", false, "edit", "demo", "request", Projects: ["app", "api"]);
        Assert.Throws<ArgumentException>(() =>
            CodingWorkspace.ValidatePlan(_root, new CodingPlan("Edit", [new FileTask(path, "Change file")]), input));
    }

    private sealed class Model : HttpMessageHandler
    {
        public TaskCompletionSource? Pause { get; set; }
        public string Last { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Pause != null) await Pause.Task.WaitAsync(ct);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Last = body.GetProperty("messages")[1].GetProperty("content").GetString()!;
            var fields = body.GetProperty("format").GetProperty("properties");
            object response;
            if (fields.TryGetProperty("files", out _))
                response = new CodingPlan("Edit", [new("app/README.md", "update"), new("api/README.md", "update")]);
            else if (fields.TryGetProperty("edits", out _))
                response = new Patch([new("marker", "updated")]);
            else response = new ChatDecision("answer", "earlier reply");
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = new { content = JsonSerializer.Serialize(response) } }) };
        }
    }
}
