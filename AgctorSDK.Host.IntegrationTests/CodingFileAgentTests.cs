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
using Moq;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class CodingFileAgentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task Diagram_toolbar_request_with_a_photo_finds_the_renderer_and_drafts_one_edit()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "demo")).FullName;
        const string file = "chat-diagrams.js", original = "mermaid.render(); button('Fit');";
        File.WriteAllText(Path.Combine(project, file), original);
        for (var i = 0; i < 8; i++)
        {
            var docs = Directory.CreateDirectory(Path.Combine(project, $"sample{i}")).FullName;
            File.WriteAllText(Path.Combine(docs, "README.md"), "Architecture overview");
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agctor:Coding:Root"] = _root, ["Agctor:Coding:StorePath"] = Path.Combine(_root, "test.db")
        }).Build();
        var workspace = new CodingWorkspace(config);
        var index = new CodingRetrieval(new SourceIndex(), new Mock<IHttpClientFactory>(MockBehavior.Strict).Object, config);
        var model = new Mock<ICodingModel>(MockBehavior.Strict);
        model.Setup(m => m.InspectAsync(It.IsAny<CodingState>(), It.IsAny<byte[][]>(), default))
            .ReturnsAsync(new VisionReport("Diagram toolbar", "Architecture Diagram Fit Download SVG"));
        model.Setup(m => m.DiscussAsync(It.IsAny<CodingState>(), default)).ReturnsAsync(new ChatDecision("edit", ""));
        model.Setup(m => m.PlanAsync(It.IsAny<CodingState>(), default)).ReturnsAsync(new CodingPlan("Add fullscreen",
            [new(file, "Add button", "create"), new(file, "Handle Escape", "edit")]));
        model.Setup(m => m.DraftAsync(It.IsAny<CodingState>(), new FileTask(file, "Add button\nHandle Escape", "edit"),
            original, It.IsAny<Action<string>>(), default)).ReturnsAsync(new Patch([new("button('Fit');", "button('Fit'); button('Fullscreen');")]));

        var flow = new CodingFlow(workspace, index, model.Object, new CodingFileAgent(), new Mock<IAgentSandbox>(MockBehavior.Strict).Object);
        var input = new CodingRequest("demo", false, "Add a full screen button to the Mermaid diagram renderer", "stub", "id", Mode: "auto");
        var run = await workspace.Store.CreateWithAttachmentsAsync(new AgentRun
        {
            Id = "test", RequestId = input.RequestId, RequestHash = "hash", Workflow = "coding", ScenarioId = "coding",
            WorkspaceId = CodingFlow.Key(project), Phase = "Vision",
            State = JsonSerializer.SerializeToElement(new CodingState(input) { PhotoCount = 1 }, JsonSerializerOptions.Web)
        }, [new byte[] { 1 }]);
        for (int step = 0; !run.IsTerminal && step < 8; step++)
        {
            var lease = await workspace.Store.ClaimAsync(TimeSpan.FromMinutes(1));
            Assert.NotNull(lease);
            await flow.StepAsync(lease, default);
            run = lease.Run;
        }
        Assert.True(run.Status == "completed", run.Summary);
        var state = CodingState.Read(run);
        Assert.Equal(file, state.Context!.Hits[0].Path);
        Assert.Equal("proposed", state.Disposition);
        Assert.Equal(file, Assert.Single(state.Changes).Path);
        model.Verify(m => m.PlanAsync(It.IsAny<CodingState>(), default), Times.Once);
        Assert.Equal(original, File.ReadAllText(Path.Combine(project, file)));
    }

    [Fact]
    public void Planner_requires_a_script_loaded_by_the_real_diagram_page()
    {
        const string owner = "App/wwwroot/js/dashboard/chat-diagrams.js";
        const string unused = "App/wwwroot/js/dashboard/code-graph.js";
        var folder = Directory.CreateDirectory(Path.Combine(_root, "App/Pages/Dashboard"));
        var page = Path.Combine(folder.FullName, "CodeGraph.cshtml");
        File.WriteAllText(page, """<script src="~/js/dashboard/chat-diagrams.js"></script>""");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, owner))!);
        const string code = "toolbar.append(button('Fit'))";
        File.WriteAllText(Path.Combine(_root, owner), code);
        var state = new CodingState(new("demo", false, "Please fix it again", "test", "id", Mode: "edit"))
        {
            History = [new("Add a fullscreen button to Mermaid diagrams", "Visual QA failed")],
            Context = new(2, 2, 0, 0, false, [new(owner, 1, SourceFiles.Hash(code), code, []), new(unused, 1, "", "", [])])
        };
        state.Context = DiagramPreview.Ground(_root, state, state.Context);
        Assert.Equal(owner, state.Context.Hits[0].Path);
        Assert.Contains("chat-diagrams.js", state.Context.Hits[1].Excerpt);
        Assert.DoesNotContain(state.Context.Hits, h => h.Path == unused);
        var plan = new CodingPlan("Add fullscreen", [new(unused, "add button")]);
        var error = Assert.Throws<ArgumentException>(() => DiagramPreview.ValidatePlan(_root, state, plan));
        Assert.Contains(owner, error.Message);
        DiagramPreview.ValidatePlan(_root, state, new("Edit toolbar", [new(owner, "add button")]));
        File.AppendAllText(page, """<script src="/js/dashboard/code-graph.js"></script>""");
        DiagramPreview.ValidatePlan(_root, state, plan);
    }

    [Fact]
    public void Planner_reconciles_writes_in_order_without_relaxing_review()
    {
        var request = new CodingRequest("demo", false, "Add fullscreen", "m", "id");
        var path = Path.Combine(_root, "viewer.js");
        File.WriteAllText(path, "original");
        var raw = new CodingPlan("Update viewer", [
            new("viewer.js", "Add button", "create"), new("ui.css", "Style it", "create"),
            new("viewer.js", " Add button ", "edit"), new("viewer.js", "Handle Escape", "edit")
        ]) { VisualPath = "/viewer" };
        var plan = CodingWorkspace.PreparePlan(_root, raw, request);
        Assert.Equal("/viewer", plan.VisualPath);
        Assert.Equal(new FileTask("viewer.js", "Add button\nHandle Escape", "edit"), plan.Files[0]);
        Assert.Equal("ui.css", plan.Files[1].Path);
        Assert.Equal(2, plan.Files.Length);
        Assert.Throws<ArgumentException>(() => CodingWorkspace.ValidatePlan(_root, raw, request));
        File.WriteAllText(Path.Combine(_root, "ui.css"), "concurrent change");
        Assert.Throws<ArgumentException>(() => CodingWorkspace.ValidatePlan(_root, plan, request));
        var single = CodingWorkspace.PreparePlan(_root, new("Update viewer", [new("viewer.js", "", "edit")]), request);
        Assert.Equal(request.Goal, Assert.Single(single.Files).Instruction);
    }

    [Fact]
    public void Planner_rejects_ambiguous_destructive_or_out_of_scope_operations()
    {
        var request = new CodingRequest("demo", false, "Update viewer", "m", "id");
        File.WriteAllText(Path.Combine(_root, "viewer.js"), "original");
        string Reject(params FileTask[] files) => Assert.Throws<ArgumentException>(() =>
            CodingWorkspace.PreparePlan(_root, new("Update", files), request)).Message;

        var edit = new FileTask("viewer.js", "Update", "edit");
        Assert.Contains("Conflicting", Reject(edit, edit with { Operation = "delete" }));
        Assert.Contains("Missing instruction", Reject(new FileTask("viewer.js", "", "delete")));
        Assert.Contains("800", Reject(edit, edit with { Instruction = new string('x', 799) }));
        Assert.Contains("Duplicate", Reject(edit, edit with { Path = "VIEWER.js", Operation = "create" }));
        Reject(edit, edit with { Operation = "copy" });
        Reject(edit with { Path = "../viewer.js", Operation = "create" });
        Reject(edit with { Path = "missing.js" });
        Reject(edit with { Path = "" });
        Reject(Enumerable.Repeat(edit, 13).ToArray());
        Assert.Throws<ArgumentException>(() => CodingWorkspace.PreparePlan(_root, new("Update", [edit]),
            request with { Projects = ["demo", "other"] }));
    }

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
    public void Refresh_replays_only_unique_edits_and_preserves_newlines_and_rollback_across_projects()
    {
        const string path = "demo/page.cshtml";
        const string before = "<style>\na{}\n</style>\n<footer/>";
        const string latest = "<script/>\r\n<style>\r\na{}\r\n</style>\r\n<footer/>";
        Directory.CreateDirectory(Path.Combine(_root, "demo"));
        var file = Path.Combine(_root, path);
        File.WriteAllText(file, latest);
        Edit[] edits = [new("<footer/>", "<footer>New</footer>"), new("a{}\n</style>", "a{}\nb{}\n</style>")];
        var after = CodingWorkspace.Render(before, edits, out var undo);
        var state = new CodingState(new("demo", false, "edit", "model", "id", Projects: ["demo", "other"]))
        {
            Plan = new("edit", [new(path, "edit", "edit")]), Disposition = "proposed",
            Changes = [new(path, SourceFiles.Hash(before), edits, "", SourceFiles.Hash(after), undo)]
        };
        Assert.Equal(path, Assert.Single(CodingReviewer.Refresh(_root, state, default)));
        Assert.Empty(CodingReviewer.Refresh(_root, state, default));
        Assert.Equal(latest, File.ReadAllText(file));
        Assert.Equal(SourceFiles.Hash(latest), VisualChecks.Scope(state).Changes.Single().Hash);
        CodingWorkspace.Apply(Path.Combine(_root, "demo"), state);
        Assert.Equal("<script/>\r\n<style>\r\na{}\r\nb{}\r\n</style>\r\n<footer>New</footer>", File.ReadAllText(file));
        CodingWorkspace.Apply(Path.Combine(_root, "demo"), state, revert: true);
        Assert.Equal(latest, File.ReadAllText(file));
    }

    [Theory]
    [InlineData("edit", "changed")]
    [InlineData("edit", "anchor anchor")]
    [InlineData("edit", "new anchor elsewhere")]
    [InlineData("edit", null)]
    [InlineData("edit", "<<<<<<< HEAD\nanchor")]
    [InlineData("delete", "changed anchor")]
    [InlineData("create", "someone else's file")]
    public void Conflict_preserves_the_entire_draft(string operation, string? content)
    {
        var first = Path.Combine(_root, "first.txt");
        File.WriteAllText(first, "external anchor");
        if (content != null) File.WriteAllText(Path.Combine(_root, "second.txt"), content);
        Proposal edit = new("first.txt", SourceFiles.Hash("anchor"), [new("anchor", "new anchor")], "",
            SourceFiles.Hash("new anchor"), [new(0, 10, "anchor")]);
        var state = new CodingState(new("demo", false, "edit", "model", "id"))
        {
            Plan = new("edit", [new("first.txt", "edit", "edit"), new("second.txt", operation, operation)]),
            Changes = [edit, operation switch
            {
                "create" => new("second.txt", null, [new("", "new")], "", SourceFiles.Hash("new"), []),
                "delete" => new("second.txt", SourceFiles.Hash("anchor"), [new("anchor", "")], "", null, Delete: true),
                _ => edit with { Path = "second.txt" }
            }]
        };
        var original = JsonSerializer.Serialize(state);
        Assert.Contains("second.txt", Assert.Throws<DraftConflictException>(() => CodingReviewer.Refresh(_root, state, default)).Message);
        Assert.Equal(original, JsonSerializer.Serialize(state));
        Assert.Equal("external anchor", File.ReadAllText(first));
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
        var poll = await client.GetFromJsonAsync<JsonElement>($"/api/coding/runs/{id}?compact=true&revision={active.Revision}", ct);
        Assert.Equal(active.Revision, poll.GetProperty("revision").GetInt64());
        Assert.False(poll.TryGetProperty("run", out _));
        Assert.Contains(poll.GetProperty("activeCalls").EnumerateArray(), call => call.GetProperty("to").GetString() == "Ollama");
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
        Assert.Equal(new FileTask("main.py", "Change greeting\nPrint the new value", "edit"), state.Plan!.Files[1]);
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

    [Fact]
    public void Apply_validates_rollback_and_content_before_writing_any_file()
    {
        var state = new CodingState(new("project", false, "edit", "stub", "id"));
        state.Changes.Add(new("a.txt", null, [new("", "alpha")], "text", SourceFiles.Hash("alpha"), []));
        state.Changes.Add(new("b.txt", null, [new("", "bravo")], "text", SourceFiles.Hash("other"), []));
        Assert.Throws<IOException>(() => CodingWorkspace.Apply(_root, state));
        Assert.Empty(Directory.GetFiles(_root));
        state.Changes[1] = state.Changes[1] with { ResultHash = SourceFiles.Hash("bravo"), Undo = [new(2, 0, "bad")] };
        Assert.Throws<IOException>(() => CodingWorkspace.Apply(_root, state));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public void Rollback_preserves_concurrent_edits_and_restores_every_other_file()
    {
        var state = new CodingState(new("project", false, "edit", "stub", "id"));
        foreach (var name in new[] { "new/first.txt", "second.txt", "last.txt" })
            state.Changes.Add(new(name, null, [new("", "agent")], "text", SourceFiles.Hash("agent"), []));
        var second = Path.Combine(_root, "second.txt");
        var last = Path.Combine(_root, "last.txt");
        var error = Assert.Throws<IOException>(() => CodingWorkspace.Apply(_root, state, writtenFile: path =>
        {
            if (path != "second.txt") return;
            File.WriteAllText(second, "external");
            File.WriteAllText(last, "other");
        }));
        Assert.Contains("second.txt", error.Message);
        Assert.Equal("external", File.ReadAllText(second));
        Assert.Equal("other", File.ReadAllText(last));
        Assert.False(Directory.Exists(Path.Combine(_root, "new")));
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
            if (fields.TryGetProperty("files", out var files))
            {
                var instruction = files.GetProperty("items").GetProperty("properties").GetProperty("instruction");
                Assert.Equal(800, instruction.GetProperty("maxLength").GetInt32());
                return Answer(new CodingPlan("Update greeting", [new("lib/greet.py", "Add greeting", "create"),
                    new("main.py", "Change greeting", "create"), new("obsolete.txt", "Remove obsolete file", "delete"),
                    new("main.py", "Print the new value", "edit")]));
            }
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
