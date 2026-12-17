using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Coding;
using AgctorSDK.Host.Services.Sandboxes;
using Microsoft.AspNetCore.Hosting;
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
    public async Task Python_policy_checks_the_CodeGraph_draft_with_the_real_renderer_and_preserves_regular_tests()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "demo")).FullName;
        void Add(string path, string content)
        {
            var file = Path.Combine(project, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, content);
        }
        const string page = "App/Pages/Dashboard/CodeGraph.cshtml";
        const string script = "App/wwwroot/js/dashboard/chat-diagrams.js";
        const string before = "function enhance() {}";
        const string after = "function enhance() { toolbar.add('Fullscreen'); }";
        Add("App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\"/>");
        Add(page, """<style>.toolbar{display:flex}</style><script src="~/js/dashboard/chat-diagrams.js"></script>""");
        Add(script, before);
        Add("App/wwwroot/js/dashboard/code-graph.js", "unused();");
        Add("App/wwwroot/css/coding.css", ".toolbar{margin:1px}");
        Add("test_demo.py", "pass");
        Add("appsettings.json", "private");
        var state = new CodingState(new("demo", false, "Add a fullscreen button to the Mermaid diagram", "stub", "req"))
        {
            Plan = new CodingPlan("Update diagram", [new(script, "Update", "edit")]) { VisualPath = "/Dashboard/CodeGraph" },
            Disposition = "proposed",
            Changes = [new(script, SourceFiles.Hash(before), [new(before, after)], "Text", SourceFiles.Hash(after),
                [new(0, after.Length, before)])]
        };
        using var factory = new AgctorWebApplicationFactory();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agctor:Sandbox:SettingsPath"] = Path.Combine(_root, "settings.json"), ["Agctor:Coding:Root"] = _root
        }).Build();
        var provider = new TestSandboxProvider();
        var service = new SandboxService([provider], config);
        var settings = new SandboxSettings(provider.Id, Reviewer: true);
        service.Save(settings);
        var checks = new ProjectChecks(new CodingWorkspace(config), service, factory.Services.GetRequiredService<IWebHostEnvironment>());
        SandboxApproval Ask() => checks.Prepare("Reviewer", "demo", "visual", state, default)!;
        var approval = Ask();
        Assert.Equal("diagram", approval.Browser!.App);
        Assert.Equal(VisualBrowser.ImageName, approval.Image);
        Assert.Equal("python:3.12-slim", checks.Prepare("Tester", "demo", "test", null, default)!.Image);
        Assert.Empty(provider.Jobs);
        await checks.ExecuteAsync(approval, state, default);
        var files = Assert.Single(provider.Jobs).Files;
        Assert.Equal(after, files["js/dashboard/chat-diagrams.js"]);
        Assert.Contains("AgctorDiagrams.enhance", files["index.html"]);
        Assert.Contains(".toolbar{display:flex}", files["index.html"]);
        Assert.Contains("lib/mermaid/mermaid.tiny-12.2.0.js", files.Keys);
        Assert.DoesNotContain("js/dashboard/code-graph.js", files.Keys);
        Assert.DoesNotContain("appsettings.json", files.Keys);
        Assert.DoesNotContain("test_demo.py", files.Keys);
        Assert.Equal(before, File.ReadAllText(Path.Combine(project, script)));
        Assert.Equal(settings, service.Read().Settings);

        service.Save(settings with { VisualImage = "local/aspnet:browser" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => checks.ExecuteAsync(approval, state, default));
        var full = Ask();
        Assert.Equal("local/aspnet:browser", full.Image);
        Assert.Equal("dotnet", full.Browser!.App);
        Assert.False(full.PrepareBrowser);
        service.Save(settings with { Reviewer = false });
        Assert.Throws<InvalidOperationException>(() => Ask());
        Assert.Single(provider.Jobs);
    }

    private string FakeMicrosandbox(byte[] screenshot)
    {
        var cli = Path.Combine(_root, "msb");
        File.WriteAllText(cli, """
            #!/bin/sh
            set -eu
            base=$(dirname "$0")
            echo "$*" >> "$base/log"
            case "$*" in
              "--version") echo "msb 0.8.5" ;;
              "doctor"|"--local rm "*) exit 0 ;;
              "image inspect --format json "*) test -f "$base/cached" ;;
              "image pull --quiet "*) touch "$base/cached" ;;
              "--local run "*) tar -tf - > "$base/files"; cat "$base/shot" ;;
              *) exit 1 ;;
            esac
            """);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.WriteAllText(Path.Combine(_root, "shot"), "AGCTOR_SCREEN:" + Convert.ToBase64String(screenshot));
        return cli;
    }

    [Fact]
    public async Task Approved_Microsandbox_visual_runs_cache_only_the_browser_and_reuse_it()
    {
        if (OperatingSystem.IsWindows()) return;
        var cli = FakeMicrosandbox(Frame());
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agctor:Sandbox:Executables:microsandbox"] = cli,
            ["Agctor:Sandbox:SettingsPath"] = Path.Combine(_root, "policy.json"), ["Agctor:Coding:Root"] = _root
        }).Build();
        var service = new SandboxService([new MicrosandboxProvider(config)], config);
        var checks = new ProjectChecks(new CodingWorkspace(config), service);
        var settings = new SandboxSettings("microsandbox");
        service.Save(settings);
        const string page = "<h1>Demo</h1>";
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(_root, "demo")).FullName, "index.html"), page);
        var state = new CodingState(new("demo", false, "Style page", "stub", "req"))
        {
            Plan = new("Style", [new("index.html", "Style")]), Applied = true, Disposition = "merged",
            Changes = [new("index.html", null, [new("", page)], "", SourceFiles.Hash(page))]
        };
        SandboxApproval Ask() => checks.Prepare("Tester", "demo", "visual", state, default)!;
        var approval = Ask();
        Assert.True(approval.PrepareBrowser);
        var log = Path.Combine(_root, "log");
        Assert.False(File.Exists(log));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            checks.ExecuteAsync(approval with { PrepareBrowser = false }, state, default));
        Assert.False(File.Exists(log));
        for (var i = 0; i < 2; i++)
            Assert.NotNull((await checks.ExecuteAsync(Ask(), state, default)).Screenshot);
        var calls = File.ReadAllLines(log);
        Assert.Equal("image pull --quiet " + VisualBrowser.ImageName, Assert.Single(calls, c => c.StartsWith("image pull ")));
        Assert.Equal(2, calls.Count(c => c.StartsWith("--local run ") && c.Contains("--no-net") &&
            c.Contains("--pull never") && c.Contains(VisualBrowser.ImageName)));
        Assert.Equal(settings, service.Read().Settings);
    }

    [Fact]
    public async Task Overview_can_prepare_the_browser_without_replacing_the_Python_toolchain()
    {
        if (OperatingSystem.IsWindows()) return;
        var cli = FakeMicrosandbox(Frame(width: 390, height: 844));
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Sandbox:Executables:microsandbox"] = cli,
                ["Agctor:Sandbox:SettingsPath"] = Path.Combine(_root, "policy.json")
            })));
        using var client = app.CreateClient();
        var service = app.Services.GetRequiredService<SandboxService>();
        var policy = service.Save(new("microsandbox"));
        var page = await client.GetStringAsync("/Dashboard");
        Assert.Contains("sb-visual-image", page);
        Assert.Contains("sb-visual-check", page);
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        const string url = "/api/sandbox/microsandbox/setup";
        var request = new MicrosandboxRequest(Guid.NewGuid(), policy.Settings, false, true, Visual: true);
        var invalid = request with { Settings = request.Settings with { VisualImage = "custom/app:browser" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url, invalid)).StatusCode);
        Assert.False(File.Exists(Path.Combine(_root, "log")));
        (await client.PostAsJsonAsync(url, request)).EnsureSuccessStatusCode();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (app.Services.GetRequiredService<MicrosandboxJobs>().Latest!.Active)
            await Task.Delay(30, timeout.Token);
        var job = (await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("job");
        Assert.Equal("completed", job.GetProperty("status").GetString());
        Assert.True(job.GetProperty("request").GetProperty("visual").GetBoolean());
        Assert.Equal(policy, service.Read());
        var calls = File.ReadAllLines(Path.Combine(_root, "log"));
        Assert.Contains("image pull --quiet " + VisualBrowser.ImageName, calls);
        Assert.DoesNotContain(calls, line => line.Contains("python:"));
        Assert.Contains("index.html", File.ReadAllText(Path.Combine(_root, "files")));
    }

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

    private static byte[] Frame(bool blank = false, int width = 1280, int height = 800)
    {
        using var image = new Image<Rgb24>(width, height);
        if (!blank)
            for (int i = 0; i < width / 2; i++)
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
