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
        Add(page, """<link href="~/css/chat-diagrams.css"><style>.toolbar{display:flex}</style><script src="~/js/dashboard/chat-diagrams.js"></script>""");
        Add("App/wwwroot/css/chat-diagrams.css", "dialog { position:fixed }");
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
        Assert.True(approval.Browser.Compare);
        Assert.True(approval.Browser.Fullscreen);
        Assert.True(approval.Browser.Responsive);
        Assert.Equal(2, provider.Jobs.Count);
        var files = provider.Jobs[0].Files;
        var baseline = provider.Jobs[1].Files;
        Assert.Equal(before, baseline["js/dashboard/chat-diagrams.js"]);
        Assert.DoesNotContain("appsettings.json", baseline.Keys);
        Assert.Contains("lib/dompurify/purify.min.js", files.Keys);
        Assert.Contains("purify.min.js", files["index.html"]);
        Assert.Equal(after, files["js/dashboard/chat-diagrams.js"]);
        Assert.Contains("AgctorDiagrams.enhance", files["index.html"]);
        Assert.Contains(".toolbar{display:flex}", files["index.html"]);
        Assert.Contains("css/chat-diagrams.css", files["index.html"]);
        Assert.Equal("dialog { position:fixed }", files["css/chat-diagrams.css"]);
        Assert.Null(approval.PreviewWarning);
        Assert.Contains("lib/mermaid/mermaid.tiny-12.2.0.js", files.Keys);
        Assert.DoesNotContain("js/dashboard/code-graph.js", files.Keys);
        Assert.DoesNotContain("appsettings.json", files.Keys);
        Assert.DoesNotContain("test_demo.py", files.Keys);
        Assert.Equal(before, File.ReadAllText(Path.Combine(project, script)));
        Assert.Equal(settings, service.Read().Settings);
        const string disconnected = "App/wwwroot/js/dashboard/code-graph.js";
        var originalPlan = state.Plan;
        var originalChanges = state.Changes;
        state.Plan = originalPlan with { Files = [new(disconnected, "Add fullscreen", "edit")] };
        state.Changes = [new(disconnected, SourceFiles.Hash("unused();"), [new("unused();", after)], "Text",
            SourceFiles.Hash(after), [new(0, after.Length, "unused();")])];
        Assert.Contains(disconnected, Ask().PreviewWarning);
        state.Plan = originalPlan;
        state.Changes = originalChanges;

        service.Save(settings with { VisualImage = "local/aspnet:browser" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => checks.ExecuteAsync(approval, state, default));
        var full = Ask();
        Assert.Equal("local/aspnet:browser", full.Image);
        Assert.Equal("dotnet", full.Browser!.App);
        Assert.False(full.PrepareBrowser);
        service.Save(settings with { Reviewer = false });
        Assert.Throws<InvalidOperationException>(() => Ask());
        Assert.Equal(2, provider.Jobs.Count);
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
    [InlineData("local")]
    [InlineData("comparison")]
    [InlineData("interaction")]
    [InlineData("mobile-error")]
    [InlineData("mobile-negative")]
    [InlineData("mobile-stuck")]
    [InlineData("missing")]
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
                {
                    Screenshot = Frame(scenario == "blank"),
                    Frames = scenario.StartsWith("mobile-") ?
                    [
                        new("/index.html", "page", Frame(), [new(10, 20, 100, 30, "button", "f-0", Toggle: true)]),
                        new("/index.html", "fullscreen", Frame(), [], true),
                        new("/index.html", "escape", Frame(), [], true),
                        new("/index.html", "alternate", Frame(width:390, height:844), [new(287, 80, 69, 26, "button", "a-0", Toggle: true)]),
                        new("/index.html", "alternate-fullscreen", Frame(width:390, height:844), [], true),
                        new("/index.html", "alternate-escape", Frame(width:390, height:844), [], scenario != "mobile-stuck")
                    ] : scenario == "interaction" ?
                    [
                        new("/index.html", "page", Frame(), [new(10, 20, 100, 30, "button", "f-0", Toggle: true)]),
                        new("/index.html", "fullscreen", Frame(), [], true),
                        new("/index.html", "escape", Frame(), [], false),
                        new("/index.html", "alternate", Frame(width:390, height:844), []),
                        new("/wrong", "page", Frame(), []),
                        new("/index.html", "page", Frame(), [])
                    ] : null
                })
        };
        var path = Path.Combine(project, "index.html");
        if (scenario == "comparison")
        {
            File.WriteAllText(path, "<h1>Greeting</h1>");
            provider.Respond = _ =>
            {
                var edited = provider.Jobs.Last().Files["index.html"].Contains("<button>");
                BrowserBox[] boxes = edited ? [new(10,20,100,30,"button","a-0","navButton"),
                    new(-1,15,100,100,"button","b-0",Overflow:true)] : [];
                return Task.FromResult(new SandboxResult(0, "") { Frames =
                    [new("/index.html", "page", Frame(red: !edited), boxes)] });
            };
        }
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
            scenario.StartsWith("mobile-") || scenario is "interaction" or "missing" ? "Add fullscreen to the greeting button" : "Add a blue greeting button", "test", Guid.NewGuid().ToString(), Mode: "edit"));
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
        if (scenario == "comparison")
        {
            // An overlapping edit must preserve the proposal and never launch a VM.
            File.WriteAllText(path, "<h1>Edited by someone else</h1>");
            await Decide(draft, "visual");
            var conflict = await Wait("completed");
            var blocked = CodingState.Read(conflict);
            Assert.Equal("conflict", blocked.Visual!.Status);
            Assert.Contains("index.html", blocked.Visual.Detail);
            Assert.Equal("proposed", blocked.Disposition);
            Assert.Equal(CodingState.Read(draft).Changes[0].Hash, blocked.Changes[0].Hash);
            Assert.Empty(provider.Jobs);

            // A new asset reference outside the patch is safe, but the approval must still
            // expire if the file changes again between the prompt and capture.
            const string prefix = "<link rel='stylesheet' href='new.css'>\n";
            const string latest = prefix + "<h1>Greeting</h1>";
            File.WriteAllText(path, latest);
            await Decide(conflict, "visual");
            var refreshed = await Wait("waiting");
            Assert.Equal("index.html", Assert.Single(CodingState.Read(refreshed).Visual!.RefreshedFiles));
            Assert.Equal(latest, File.ReadAllText(path));
            File.AppendAllText(path, "\n<footer></footer>");
            await Reply(refreshed, "local");
            draft = await Wait("completed");
            Assert.Empty(provider.Jobs);
            Assert.Null(CodingState.Read(draft).Visual!.Screenshot);
            Assert.Contains("Request fresh approval", CodingState.Read(draft).Visual!.Detail);
            var baseline = File.ReadAllText(path);
            await Decide(draft, "visual");
            await Reply(await Wait("waiting"), "local");
            draft = await Wait("completed");
            var original = Assert.Single(CodingState.Read(draft).Visual!.Frames);
            Assert.Equal("added", Assert.Single(original.Marks!).Kind);
            Assert.NotNull(original.Before);
            Assert.Equal(baseline, File.ReadAllText(path));
            Assert.Equal(baseline, provider.Jobs.Last().Files["index.html"]);
            var expected = baseline.Replace("<h1>Greeting</h1>", "<button>Hello</button>");
            Assert.Equal(expected, provider.Jobs.First().Files["index.html"]);
            var prior = await client.GetFromJsonAsync<JsonElement>(url + "/screenshot/" + original.Before);
            var current = await client.GetFromJsonAsync<JsonElement>(url + "/screenshot/" + original.Capture);
            Assert.NotEqual(prior.GetProperty("jpeg").GetString(), current.GetProperty("jpeg").GetString());
            Assert.Empty(stub.Images);
            await Decide(draft, "visual");
            await Reply(await Wait("waiting"), "capture");
            var reviewed = await Wait("completed");
            var second = CodingState.Read(reviewed).Visual!;
            Assert.Equal("passed", second.Status);
            Assert.Empty(second.RefreshedFiles);
            Assert.Equal(current.GetProperty("jpeg").GetString(), Assert.Single(stub.Images).GetProperty("images")[0].GetString());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url + "/screenshot/" + original.Before)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url + "/screenshot/" + original.Capture)).StatusCode);
            // A later save must never be silently accepted by an earlier merge decision.
            File.AppendAllText(path, "\n<!-- saved after review -->");
            baseline = File.ReadAllText(path);
            expected = baseline.Replace("<h1>Greeting</h1>", "<button>Hello</button>");
            await Decide(reviewed, "merge");
            var updated = await Wait("completed");
            Assert.Equal("proposed", CodingState.Read(updated).Disposition);
            Assert.Null(CodingState.Read(updated).Visual);
            Assert.Equal(baseline, File.ReadAllText(path));
            await Decide(updated, "merge");
            await Reply(await Wait("waiting"), "skip");
            var merged = await Wait("completed");
            Assert.Equal(expected, File.ReadAllText(path));
            await Decide(merged, "revert");
            Assert.Equal("reverted", CodingState.Read(await Wait("completed")).Disposition);
            Assert.Equal(baseline, File.ReadAllText(path));
            return;
        }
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
        else await Reply(pending, scenario is "skip" or "local" ? scenario : "capture");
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
        if (scenario.StartsWith("mobile-"))
        {
            var mobile = Assert.Single(check.Frames, f => f.Step == "alternate");
            Assert.Equal(6, check.Tests.Length);
            Assert.Contains(mobile.Marks!, m => m.Kind == "control" && m.X == 287 && m.Y == 80);
            Assert.Equal(3, check.Tests.Count(t => t.View == "alternate"));
            Assert.Equal(scenario == "mobile-error" ? "passed" : "failed", check.Status);
            Assert.Equal(scenario == "mobile-error", mobile.BrowserVerified);
            Assert.NotEqual("captured", mobile.Status);
            Assert.Contains("390", stub.Images.Last().GetProperty("content").GetString());
            if (mobile.BrowserVerified) Assert.Contains("Browser verified", check.Detail);
        }
        else if (scenario is "interaction" or "missing")
        {
            Assert.Equal(scenario == "interaction" ? "failed" : "inconclusive", check.Status);
            Assert.Equal(scenario == "interaction" ? 4 : 1, check.Frames.Length);
            Assert.Equal(scenario == "interaction" ? 2 : 1, stub.Images.Count);
            Assert.DoesNotContain(check.Frames, f => f.Route == "/wrong");
            Assert.All(check.Frames, f => Assert.True(f.NewPage && f.Before == null));
            Assert.Contains(check.Tests, t => t.Name.Contains("Escape") && t.Status != "passed");
            foreach (var f in check.Frames)
                (await client.GetAsync(url + "/screenshot/" + f.Capture)).EnsureSuccessStatusCode();
        }
        else if (scenario is "passed" or "failed" or "unknown")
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
            foreach (var agent in new[] { "Visual QA", "Browser Agent", "Visual Inspector", "Vision", "Sandbox", "Ollama" }) Assert.Contains(agent, graph);
            Assert.DoesNotContain(jpeg!, graph);
        }
        else
        {
            Assert.Empty(stub.Images);
            if (scenario is "no-vision" or "local")
            {
                Assert.NotNull(check.Screenshot);
                Assert.Equal("inconclusive", check.Status);
                Assert.False(check.SendToVision);
                if (scenario == "no-vision") Assert.Contains("Only a screenshot", pending.Question.Prompt);
            }
            else if (scenario != "cancel") Assert.Equal(scenario == "skip" ? "skipped" : "unavailable", check.Status);
        }
        await Decide(done, "revert");
        Assert.Equal("reverted", CodingState.Read(await Wait("completed")).Disposition);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Inspector_separates_removals_repairs_and_new_pages_from_unchanged_pixels()
    {
        var input = new CodingState(new("demo", false, "Fix the navigation", "stub", "id"))
        {
            Changes = [new("main.css", null, [new("", ".navButton { color:blue }")], "", null)]
        };
        BrowserBox button = new(4, 5, 100, 40, "button", "a-0", "navButton");
        var after = Frame();
        var before = Frame(blank:true);
        VisualMark[] Compare(BrowserBox[] nodes, BrowserBox[] previous, bool created = false) =>
            VisualInspector.Compare(input, after, nodes, before, previous, created);
        Assert.Empty(VisualInspector.Compare(input, after, [button], after, [button], false));
        Assert.Equal("added", Assert.Single(Compare([button], [])).Kind);
        Assert.Equal("removed", Assert.Single(Compare([], [button])).Kind);
        var fix = Assert.Single(Compare([button], [button]));
        Assert.Equal("fix", fix.Kind);
        Assert.Equal("main.css", fix.Source);
        Assert.Empty(Compare([button], [], true));
        Assert.Equal("issue", Assert.Single(Compare([button with { Overflow = true }], [], true)).Kind);
        Assert.Equal("Changed pixels", Assert.Single(Compare([], [])).Label);
    }

    [Fact]
    public void Inspector_limits_routes_and_treats_new_and_modified_pages_separately()
    {
        var state = new CodingState(new("demo", false, "Make pages responsive", "stub", "req"));
        state.Changes.Add(new("pages/a/index.html", "hash", [], "", null));
        for (int n = 0; n < 7; n++) state.Changes.Add(new($"pages/b/page{n}.html", null, [], "", null));
        var files = new Dictionary<string,string>();
        var target = VisualChecks.Inspection(VisualChecks.Resolve(files, state), state, files);
        Assert.Equal("pages/", target.Directory);
        Assert.Equal("/a/index.html", target.Route);
        Assert.Equal(6, target.Routes.Length);
        Assert.Equal(2, target.Omitted);
        Assert.False(target.IsNew(target.Route));
        Assert.True(target.IsNew("/b/page1.html"));
        Assert.True(target.Compare && target.Responsive);
        Assert.False(target.Fullscreen);
        Assert.Equal(target, JsonSerializer.Deserialize<VisualTarget>(JsonSerializer.Serialize(target)));
        files["package.json"] = """{"scripts":{"dev":"next dev"}}""";
        state.Changes = [new("src/app/settings/page.tsx", null, [], "", null),
            new("src/app/orders/[id]/page.tsx", null, [], "", null), new("src/app/page.tsx", null, [], "", null)];
        target = VisualChecks.Inspection(VisualChecks.Resolve(files, state), state, files);
        Assert.Equal(new[] { "/settings", "/" }, target.Routes);
        Assert.All(target.Routes, route => Assert.True(target.IsNew(route)));
        Assert.False(target.Compare);
    }

    [Fact]
    public void Gallery_transport_rejects_partial_unbounded_or_mixed_output()
    {
        BrowserFrame frame = new("/index.html", "page", Frame(), []);
        string Pack(BrowserFrame[] frames) => "AGCTOR_GALLERY:" + JsonSerializer.Serialize(frames, JsonSerializerOptions.Web);
        var payload = Pack([frame]);
        Assert.Equal(frame.Jpeg, Assert.Single(VisualBrowser.Decode(0, payload).Frames!).Jpeg);
        Assert.Null(VisualBrowser.Decode(0, "log" + payload).Frames);
        Assert.Null(VisualBrowser.Decode(0, payload[..^1]).Frames);
        Assert.Null(VisualBrowser.Decode(0, Pack(Enumerable.Repeat(frame,12).ToArray())).Frames);
        Assert.Null(VisualBrowser.Decode(0, Pack([frame with { Boxes = new BrowserBox[161] }])).Frames);
        Assert.Null(VisualBrowser.Decode(43, payload).Frames);
    }

    private static byte[] Frame(bool blank = false, int width = 1280, int height = 800, bool red = false)
    {
        using var image = new Image<Rgb24>(width, height);
        if (!blank)
            for (int i = 0; i < width / 2; i++)
            for (int j = 0; j < 100; j++) image[i, j] = red ? new Rgb24(190, 50, 20) : new Rgb24(20, 50, 190);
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
            if (Images.Count == 2 && scenario is "mobile-error" or "mobile-stuck")
                throw new HttpRequestException("Offline");
            var schema = body.GetProperty("format").GetProperty("properties");
            object answer = schema.TryGetProperty("files", out _)
                ? new CodingPlan("Create button", [new FileTask("index.html", "Add button", scenario == "comparison" ? "edit" : "create")])
                : schema.TryGetProperty("edits", out _)
                    ? new Patch([new Edit(scenario == "comparison" ? "<h1>Greeting</h1>" : "", "<button>Hello</button>")])
                    : scenario.StartsWith("mobile-")
                    ? new VisualFinding(Images.Count == 2 && scenario == "mobile-negative" ? "failed" : "passed", "Toolbar inspection")
                    : new VisualFinding(scenario is "interaction" or "missing" or "comparison" ? "passed" : scenario, "Blue button at top left");
            return Ok(new { message = new { content = JsonSerializer.Serialize(answer, JsonSerializerOptions.Web) } });
        }
    }
}
