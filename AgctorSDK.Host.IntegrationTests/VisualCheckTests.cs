using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Coding;
using AgctorSDK.Host.Services.Sandboxes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class VisualCheckTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public void Planner_hints_and_edits_identify_UI_and_only_allow_local_page_paths()
    {
        var state = new CodingState(new("demo", false, "Update a query", "model", "id"))
        {
            Changes = [new("query.ts", null, [new("", "return 1")], "", null)]
        };
        Assert.False(VisualChecks.Needed(state));
        state.Changes = [new("App/Pages/Dashboard/CodeGraph.cshtml", null, [], "", null)];
        Assert.True(VisualChecks.Needed(state));
        var files = new Dictionary<string, string> { ["App/App.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk.Web\"/>" };
        var page = VisualChecks.Resolve(files, state);
        Assert.Equal("/Dashboard/CodeGraph", page.Route);
        Assert.Equal("dotnet", page.App);
        state.Changes = [new("index.js", null, [new("", "document.createElement('div')")], "", null)];
        Assert.True(VisualChecks.Needed(state));
        files = new() { ["package.json"] = """{"scripts":{"dev":"vite"}}""" };
        state.Plan = new CodingPlan("Style the account view", []) { VisualPath = "/account" };
        Assert.Equal("dev", VisualChecks.Resolve(files, state).App);
        foreach (var bad in new[] { "//remote/page", "https://example.org", "/../page", "/%2e%2e/", "/a?query", "/x;pwd" })
        {
            state.Plan = state.Plan with { VisualPath = bad };
            Assert.Throws<InvalidOperationException>(() => VisualChecks.Resolve(files, state));
        }
    }

    [Fact]
    public void Multi_project_chats_scope_the_check_to_the_changed_project()
    {
        var state = new CodingState(new("api", false, "New UI", "model", "id", Projects: ["api", "web"]))
        {
            Plan = new CodingPlan("Style", [new FileTask("web/index.html", "Style")]),
            Changes = [new("web/index.html", null, [], "", null)]
        };
        var scoped = VisualChecks.Scope(state);
        Assert.Equal("web", scoped.Input.Project);
        Assert.False(scoped.Input.Multi);
        Assert.Equal("index.html", scoped.Changes.Single().Path);
        Assert.Equal("index.html", scoped.Plan!.Files.Single().Path);
        Assert.Equal("web/index.html", state.Changes.Single().Path);
        state.Changes.Add(new("api/other.html", null, [], "", null));
        Assert.Throws<InvalidOperationException>(() => VisualChecks.Scope(state));
    }

    [Fact]
    public void Screenshots_are_bounded_sanitized_and_separate_from_diagnostics()
    {
        var target = new VisualTarget("static", "", "index.html", "/index.html", 1280, 800);
        Assert.Throws<InvalidDataException>(() => VisualBrowser.Sanitize(null, target));
        Assert.Throws<InvalidDataException>(() => VisualBrowser.Sanitize(new byte[2_100_000], target));
        Assert.Throws<InvalidDataException>(() => VisualBrowser.Sanitize(Frame(blank: true), target));
        Assert.Throws<InvalidDataException>(() => VisualBrowser.Sanitize(Frame(), target with { Width = 390 }));
        var framed = "AGCTOR_SCREEN:" + Convert.ToBase64String(Frame());
        Assert.Null(VisualBrowser.Decode(42, framed).Screenshot);
        Assert.Null(VisualBrowser.Decode(0, "arbitrary log " + framed).Screenshot);
        Assert.Null(VisualBrowser.Decode(0, "AGCTOR_SCREEN:bad").Screenshot);
        var result = VisualBrowser.Decode(0, framed);
        Assert.Empty(result.Output);
        Assert.Equal("JPEG", Image.DetectFormat(VisualBrowser.Sanitize(result.Screenshot, target)).Name);
    }

    [Fact]
    public async Task Visual_preset_probes_the_guest_and_keeps_large_frames_out_of_command_logs()
    {
        if (OperatingSystem.IsWindows()) return;
        var cli = Path.Combine(_root, "fake-runtime");
        var sample = new VisualTarget("static", "", "index.html", "/index.html", 390, 844);
        var jpeg = VisualBrowser.Sanitize(Frame(), sample with { Width = 1280, Height = 800 });
        Assert.True(Convert.ToBase64String(jpeg).Length > 6000);
        File.WriteAllText(Path.Combine(_root, "capture"), "AGCTOR_SCREEN:" + Convert.ToBase64String(jpeg));
        File.WriteAllText(cli, """
            #!/bin/sh
            set -eu
            base=$(dirname "$0")
            case " $* " in
              *" rm "*) echo cleaned > "$base/removed"; exit 0 ;;
            esac
            printf '%s\n' "$@" > "$base/args"
            tar -tf - > "$base/files"
            echo diagnostic >&2
            cat "$base/capture"
            """);
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agctor:Sandbox:Executables:microsandbox"] = cli,
            ["Agctor:Sandbox:Executables:docker"] = cli
        }).Build();
        var sandbox = new SandboxService([new MicrosandboxProvider(config), new DockerSandboxProvider(config)], config);
        foreach (var provider in sandbox.Providers)
        {
            var settings = new SandboxSettings(provider.Id, VisualBrowser.ImageName);
            var job = new SandboxJob(new Dictionary<string, string> { [VisualBrowser.DriverPath] = VisualBrowser.Driver.Value },
                [VisualBrowser.Command(sample)]) { Browser = sample };
            var result = await provider.RunAsync(settings, job, default);
            Assert.Equal(jpeg, result.Screenshot);
            Assert.Empty(result.Output);
            Assert.Contains(VisualBrowser.DriverPath, File.ReadAllText(Path.Combine(_root, "files")));
            var args = File.ReadAllLines(Path.Combine(_root, "args"));
            Assert.Contains("node", args);
            Assert.Contains(provider.Id == "microsandbox" ? "--no-net" : "--network=none", args);
            Assert.True(File.Exists(Path.Combine(_root, "removed")));
            // A successful exit alone cannot make the Overview readiness check pass.
            await Assert.ThrowsAsync<InvalidDataException>(() => sandbox.CheckAsync(settings, default));
            Assert.Contains("index.html", File.ReadAllText(Path.Combine(_root, "files")));
        }
    }

    [Theory]
    [InlineData("passed")]
    [InlineData("failed")]
    [InlineData("unknown")]
    [InlineData("no-vision")]
    [InlineData("skip")]
    [InlineData("stale")]
    [InlineData("cancel")]
    [InlineData("blank")]
    [InlineData("launch-error")]
    public async Task Visual_changes_require_approval_and_preserve_revert(string scenario)
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "demo")).FullName;
        File.WriteAllText(Path.Combine(project, "appsettings.json"), "private-marker");
        var provider = new TestSandboxProvider
        {
            Respond = _ => Task.FromResult(new SandboxResult(scenario == "launch-error" ? 42 : 0, "secret-log")
                { Screenshot = Frame(scenario == "blank") })
        };
        var stub = new Model(scenario);
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            TestSandboxProvider.Register(builder, _root, provider);
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Coding:Root"] = _root, ["Agctor:Coding:EmbeddingModel"] = ""
            }));
            builder.ConfigureServices(s =>
            {
                foreach (var name in new[] { "Coding", "OllamaDiscovery" })
                    s.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => stub);
            });
        });
        app.Services.GetRequiredService<SandboxService>().Save(new(provider.Id, "demo:chromium", Reviewer: true));
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        var started = await client.PostAsJsonAsync("/api/coding/runs", new CodingRequest("demo", false,
            "Add a blue greeting button", "test", Guid.NewGuid().ToString(), Mode: "edit"));
        started.EnsureSuccessStatusCode();
        var url = "/api/coding/runs/" + (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        async Task<AgentRun> Wait(string status)
        {
            for (int i = 0; i < 200; i++)
            {
                var body = await client.GetFromJsonAsync<JsonElement>(url);
                var run = body.GetProperty("run").Deserialize<AgentRun>(JsonSerializerOptions.Web)!;
                if (run.Status == status) return run;
                Assert.False(run.IsTerminal, run.Summary + " " + CodingState.Read(run).Visual?.Detail);
                await Task.Delay(40);
            }
            throw new TimeoutException();
        }
        async Task Decide(AgentRun run, string choice) =>
            (await client.PostAsJsonAsync(url + "/changes", new { run.Revision, choice })).EnsureSuccessStatusCode();
        async Task Reply(AgentRun run, string choice) =>
            (await client.PostAsJsonAsync(url + "/reply", new { run.Revision, questionId = run.Question!.Id, choice })).EnsureSuccessStatusCode();
        var draft = await Wait("completed");
        var path = Path.Combine(project, "index.html");
        Assert.False(File.Exists(path));
        if (scenario == "passed")
        {
            await Decide(draft, "visual");
            var preview = await Wait("waiting");
            Assert.Equal("Reviewer", CodingState.Read(preview).Visual!.Approval!.Agent);
            await Reply(preview, "capture");
            draft = await Wait("completed");
            Assert.False(File.Exists(path));
            Assert.True(CodingState.Read(draft).Visual!.Status == "passed", CodingState.Read(draft).Visual!.Detail);
            Assert.Contains("Hello", Assert.Single(provider.Jobs).Files["index.html"]);
            provider.Jobs.Clear();
            stub.Images.Clear();
        }
        await Decide(draft, "merge");
        var pending = await Wait("waiting");
        Assert.True(File.Exists(path));
        Assert.Equal("visual", pending.Question!.Kind);
        Assert.Equal("Tester", CodingState.Read(pending).Visual!.Approval!.Agent);
        Assert.Empty(provider.Jobs);
        Assert.Empty(stub.Images);
        if (scenario == "stale") File.WriteAllText(Path.Combine(project, "other.css"), "/* changed */");
        if (scenario == "cancel") (await client.PostAsJsonAsync(url + "/cancel", new { })).EnsureSuccessStatusCode();
        else await Reply(pending, scenario == "skip" ? "skip" : "capture");
        var done = await Wait(scenario == "cancel" ? "cancelled" : "completed");
        var check = CodingState.Read(done).Visual!;
        Assert.Equal("merged", CodingState.Read(done).Disposition);
        Assert.DoesNotContain("secret-log", done.State.GetRawText());
        if (scenario is "skip" or "cancel" or "stale") Assert.Empty(provider.Jobs);
        else
        {
            var job = Assert.Single(provider.Jobs);
            Assert.Equal("/index.html", job.Browser!.Route);
            Assert.Contains("Page.captureScreenshot", job.Files[VisualBrowser.DriverPath]);
            Assert.DoesNotContain("appsettings.json", job.Files.Keys);
            Assert.Equal("node", Assert.Single(job.Commands)[0]);
        }
        if (scenario is "passed" or "failed" or "unknown")
        {
            Assert.True((scenario == "unknown" ? "inconclusive" : scenario) == check.Status, check.Detail);
            var chat = Assert.Single(stub.Images);
            Assert.DoesNotContain("private-marker", chat.GetRawText());
            var jpeg = chat.GetProperty("images")[0].GetString();
            Assert.DoesNotContain(jpeg!, done.State.GetRawText());
            var stored = await client.GetFromJsonAsync<JsonElement>(url + "/screenshot/" + check.Screenshot);
            Assert.Equal(jpeg, stored.GetProperty("jpeg").GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url + "/screenshot/wrong")).StatusCode);
            Assert.Empty((await client.GetFromJsonAsync<byte[][]>(url + "/photos"))!);
            var graph = await client.GetStringAsync(url + "/graph");
            foreach (var agent in new[] { "Visual QA", "Vision", "Sandbox", "Ollama" }) Assert.Contains(agent, graph);
            Assert.DoesNotContain(jpeg!, graph);
        }
        else
        {
            Assert.Empty(stub.Images);
            if (scenario == "no-vision")
            {
                Assert.NotNull(check.Screenshot);
                Assert.Equal("inconclusive", check.Status);
                Assert.Contains("Only a screenshot", pending.Question.Prompt);
            }
            else if (scenario != "cancel") Assert.Equal(scenario == "skip" ? "skipped" : "unavailable", check.Status);
        }
        await Decide(done, "revert");
        Assert.Equal("reverted", CodingState.Read(await Wait("completed")).Disposition);
        Assert.False(File.Exists(path));
    }

    private static byte[] Frame(bool blank = false)
    {
        using var image = new Image<Rgb24>(1280, 800);
        if (!blank)
            for (int i = 0; i < 640; i++)
            for (int j = 0; j < 100; j++) image[i, j] = new Rgb24(20, 50, 190);
        using var buffer = new MemoryStream();
        image.SaveAsPng(buffer);
        return buffer.ToArray();
    }

    private sealed class Model(string scenario) : HttpMessageHandler
    {
        public List<JsonElement> Images { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static HttpResponseMessage Ok(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/show"))
                return Ok(new { capabilities = scenario == "no-vision" ? new[] { "completion" } : new[] { "completion", "vision" } });
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var user = body.GetProperty("messages")[1];
            if (user.TryGetProperty("images", out _)) Images.Add(user);
            var schema = body.GetProperty("format").GetProperty("properties");
            object answer = schema.TryGetProperty("files", out _)
                ? new CodingPlan("Create button", [new FileTask("index.html", "Add button", "create")])
                : schema.TryGetProperty("edits", out _)
                    ? new Patch([new Edit("", "<button>Hello</button>")])
                    : new VisualFinding(scenario, "Blue button at top left");
            return Ok(new { message = new { content = JsonSerializer.Serialize(answer, JsonSerializerOptions.Web) } });
        }
    }
}
