using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Coding;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class CodingFileAgentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Review_replays_the_whole_draft_and_rejects_conflicts_stale_sources_and_invalid_rollback()
    {
        var path = Path.Combine(_root, "old.txt");
        File.WriteAllText(path, "before");
        var state = new CodingState(new("demo", false, "edit", "model", "id"))
        {
            Plan = new("edit", [new("new.json", "create", "create"), new("old.txt", "edit", "edit")])
        };
        state.Changes.Add(new("new.json", null, [new("", "{}")], "", SourceFiles.Hash("{}"), []));
        Assert.Throws<InvalidOperationException>(() => CodingReviewer.Inspect(_root, state, default));
        Proposal EditFile(string text) => new("old.txt", SourceFiles.Hash("before"), [new("before", text)], "",
            SourceFiles.Hash(text), [new(0, text.Length, "before")]);
        state.Changes.Add(EditFile("<<<<<<< HEAD"));
        Assert.Contains("conflict", Assert.Throws<InvalidOperationException>(() => CodingReviewer.Inspect(_root, state, default)).Message);
        state.Changes[1] = EditFile("after") with { Undo = [] };
        Assert.Contains("rollback", Assert.Throws<InvalidOperationException>(() => CodingReviewer.Inspect(_root, state, default)).Message);
        state.Changes[1] = EditFile("after");
        Assert.Equal(1, CodingReviewer.Inspect(_root, state, default).SyntaxChecks);
        File.WriteAllText(path, "external");
        Assert.Throws<IOException>(() => CodingReviewer.Inspect(_root, state, default));
        Assert.Equal("external", File.ReadAllText(path));
        Assert.False(File.Exists(Path.Combine(_root, "new.json")));
    }

    [Fact]
    public async Task Confirmation_streams_a_real_draft_then_merges_and_reverts_create_edit_and_delete()
    {
        var demo = Directory.CreateDirectory(Path.Combine(_root, "demo")).FullName;
        var existing = Path.Combine(demo, "main.py");
        var added = Path.Combine(demo, "lib/greet.py");
        var obsolete = Path.Combine(demo, "obsolete.txt");
        File.WriteAllText(existing, "print('old')\r\n");
        File.WriteAllText(obsolete, "old text\r\n");
        var model = new Model();
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Coding:Root"] = _root, ["Agctor:Coding:EmbeddingModel"] = ""
            }));
            builder.ConfigureServices(s => s.AddHttpClient("Coding").ConfigurePrimaryHttpMessageHandler(() => model));
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        const string confirm = "Yes go a head and make those changes!";
        var intro = await Start(confirm, "ask");
        Assert.Empty(CodingState.Read(await Wait(intro)).Changes);
        var id = await Start(confirm, "auto", intro);
        await model.Started.Task.WaitAsync(ct);
        var active = await Read(id);
        var path = $"/api/coding/runs/{id}/files?revision={active.Revision}";
        using var preview = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
        preview.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await preview.Content.ReadAsStreamAsync(ct));
        await model.Frame("{\"edits\":[{\"search\":\"\",\"replace\":\"print(\\\"hello", false);
        string frame;
        do { frame = (await reader.ReadLineAsync(ct))!; Assert.NotNull(frame); }
        while (!frame.Contains("hello"));
        var live = JsonSerializer.Deserialize<JsonElement>(frame);
        Assert.Equal("lib/greet.py", live.GetProperty("path").GetString());
        Assert.Equal("print(\"hello", live.GetProperty("text").GetString());
        Assert.Equal("replace", live.GetProperty("field").GetString());
        Assert.DoesNotContain("hidden", frame);
        Assert.False(File.Exists(added));
        await model.Frame("\\\")\\n\"}]}", true);
        var proposal = await Wait(id);
        var state = CodingState.Read(proposal);
        Assert.Equal("proposed", state.Disposition);
        Assert.Equal(3, state.Changes.Count);
        Assert.True(state.Changes[2].Delete);
        Assert.Equal(2, model.Drafts);
        Assert.Equal(1, model.Discussions);
        Assert.Equal("print('old')\r\n", File.ReadAllText(existing));
        Assert.True(File.Exists(obsolete));
        Assert.False(File.Exists(added));
        Assert.Equal(HttpStatusCode.NoContent, (await client.GetAsync(path, ct)).StatusCode);
        var graph = await client.GetStringAsync($"/api/coding/runs/{id}/graph", ct);
        Assert.Equal(3, state.Review!.Files);
        Assert.Equal(1, state.Review.Deletions);
        Assert.Equal(0, state.Review.SyntaxChecks);
        var routes = JsonSerializer.Deserialize<JsonElement>(graph).GetProperty("graph").GetProperty("edges")
            .EnumerateArray().Select(e => (e.GetProperty("from").GetString(), e.GetProperty("to").GetString())).ToArray();
        foreach (var name in new[] { "Indexer", "Planner", "Coder", "Reviewer" })
        {
            Assert.Contains(("Tech Lead", name), routes);
            Assert.Contains((name, "Tech Lead"), routes);
        }
        Assert.DoesNotContain("Tester", graph);
        Assert.DoesNotContain("print(", graph);
        var merged = await Decide(proposal, "merge");
        Assert.Equal("print(\"hello\")\n", File.ReadAllText(added));
        Assert.Equal("print('new')\r\n", File.ReadAllText(existing));
        Assert.False(File.Exists(obsolete));
        await Decide(merged, "revert");
        Assert.False(File.Exists(added));
        Assert.Equal("print('old')\r\n", File.ReadAllText(existing));
        Assert.Equal("old text\r\n", File.ReadAllText(obsolete));

        async Task<string> Start(string goal, string mode, string? parent = null)
        {
            var response = await client.PostAsJsonAsync("/api/coding/runs",
                new CodingRequest("demo", false, goal, "gemma4", Guid.NewGuid().ToString(), Mode: mode, ParentId: parent), ct);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;
        }
        async Task<AgentRun> Read(string runId) =>
            (await client.GetFromJsonAsync<JsonElement>("/api/coding/runs/" + runId, ct))
            .GetProperty("run").Deserialize<AgentRun>(JsonSerializerOptions.Web)!;
        async Task<AgentRun> Wait(string runId)
        {
            AgentRun run;
            while (!(run = await Read(runId)).IsTerminal) await Task.Delay(30, ct);
            Assert.True(run.Status == "completed", run.Summary);
            return run;
        }
        async Task<AgentRun> Decide(AgentRun run, string choice)
        {
            (await client.PostAsJsonAsync($"/api/coding/runs/{id}/changes", new { run.Revision, choice }, ct)).EnsureSuccessStatusCode();
            return await Wait(id);
        }
    }

    [Fact]
    public void Delete_checks_all_hashes_and_never_overwrites_a_recreated_file()
    {
        var file = Path.Combine(_root, "old.txt");
        var input = new CodingRequest("demo", false, "remove old.txt", "m", "req");
        var state = new CodingState(input);
        state.Changes.Add(new("new.txt", null, [new("", "added")], "Text", SourceFiles.Hash("added"), []));
        state.Changes.Add(new("old.txt", SourceFiles.Hash("old"), [new("old", "")], "Delete", null, Delete: true));
        File.WriteAllText(file, "modified");
        Assert.Throws<IOException>(() => CodingWorkspace.Apply(_root, state));
        var added = Path.Combine(_root, "new.txt");
        Assert.False(File.Exists(added));
        File.WriteAllText(file, "old");
        CodingWorkspace.Apply(_root, state);
        File.WriteAllText(file, "recreated");
        Assert.Throws<IOException>(() => CodingWorkspace.Apply(_root, state, true));
        Assert.Equal("recreated", File.ReadAllText(file));
        Assert.True(File.Exists(added));
        foreach (var invalid in new[] { "../escape.txt", "missing.txt", ".env", "bin/other.cs" })
            Assert.Throws<ArgumentException>(() => CodingWorkspace.ValidatePlan(_root,
                new("Remove", [new(invalid, "remove", "delete")]), input));
    }

    private sealed class Model : HttpMessageHandler
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Pipe _pipe = new();
        public int Drafts, Discussions;
        public async Task Frame(string content, bool done)
        {
            var frame = new { message = new { content, thinking = "hidden" }, done };
            await _pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(frame) + "\n"));
            if (done) await _pipe.Writer.CompleteAsync();
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static HttpResponseMessage Answer(object result) => new(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { message = new { content = JsonSerializer.Serialize(result, JsonSerializerOptions.Web) } })
            };
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var fields = body.GetProperty("format").GetProperty("properties");
            if (fields.TryGetProperty("intent", out _))
            {
                Discussions++;
                return Answer(new ChatDecision("answer", "Update main.py, add lib/greet.py and delete obsolete.txt."));
            }
            if (fields.TryGetProperty("files", out _))
                return Answer(new CodingPlan("Update greeting", [new("lib/greet.py", "Add greeting", "create"),
                    new("main.py", "Change greeting", "edit"), new("obsolete.txt", "Remove obsolete file", "delete")]));
            Assert.True(body.GetProperty("stream").GetBoolean());
            if (++Drafts == 1)
            {
                Started.TrySetResult();
                var stream = new StreamContent(_pipe.Reader.AsStream());
                stream.Headers.ContentType = new("application/x-ndjson");
                return new(HttpStatusCode.OK) { Content = stream };
            }
            var prompt = JsonSerializer.Deserialize<JsonElement>(body.GetProperty("messages")[1].GetProperty("content").GetString()!);
            Assert.Equal("print('old')\r\n", prompt.GetProperty("data").GetProperty("source").GetString());
            return Answer(new Patch([new("old", "new")]));
        }
    }
}
