using Microsoft.AspNetCore.Hosting;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Host.Services.Coding;
using AgctorSDK.Host.Services.Sandboxes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgctorSDK.Host.IntegrationTests;

internal sealed class TestSandboxProvider : ISandboxProvider
{
    public string Id => "fixture";
    public string Name => "Test sandbox";
    public string Description => "In-memory test provider";
    public List<SandboxJob> Jobs { get; } = [];
    public Func<CancellationToken, Task<SandboxResult>>? Respond { get; set; }

    public Task<SandboxResult> RunAsync(SandboxSettings settings, SandboxJob job, CancellationToken ct)
    {
        Jobs.Add(job);
        return Respond?.Invoke(ct) ?? Task.FromResult(new SandboxResult(0, job.Files.ContainsKey("probe.txt") ? "agctor-ready" : "fixture completed"));
    }

    public static void Register(IWebHostBuilder builder, string root, TestSandboxProvider provider)
    {
        var path = Path.Combine(root, "settings", "sandbox.json");
        var config = new Dictionary<string, string?> { ["Agctor:Sandbox:SettingsPath"] = path };
        var service = new SandboxService([provider], new ConfigurationBuilder().AddInMemoryCollection(config).Build());
        service.Save(new(provider.Id, Reviewer: true));
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(config));
        builder.ConfigureServices(s => s.AddSingleton<ISandboxProvider>(provider));
    }
}

public sealed class SandboxTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task Overview_is_local_only_and_checks_a_sample_without_changing_the_active_provider()
    {
        var fake = new TestSandboxProvider();
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
                { ["Agctor:Sandbox:SettingsPath"] = Path.Combine(_root, "sandbox.json") }));
            builder.ConfigureServices(s => s.AddSingleton<ISandboxProvider>(fake));
        });
        using var client = app.CreateClient();
        Assert.Contains("sb-provider", await client.GetStringAsync("/Dashboard"));
        const string url = "/api/sandbox";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(url)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        client.DefaultRequestHeaders.Add("Origin", "https://unrelated.example");
        var settings = new SandboxSettings(fake.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(url, settings)).StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        var data = await client.GetFromJsonAsync<JsonElement>(url);
        var providers = data.GetProperty("providers").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToArray();
        Assert.Contains("microsandbox", providers);
        Assert.Contains("docker", providers);
        Assert.Equal("off", data.GetProperty("settings").GetProperty("provider").GetString());
        foreach (var invalid in new[] { settings with { Image = "--privileged" }, settings with { Provider = "host" },
                     settings with { VisualImage = "--privileged" }, settings with { VisualImage = "python:3.12-slim" },
                     settings with { Image = "file:///tmp/disk" }, settings with { Cpus = 0 }, settings with { TimeoutSeconds = 500 } })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(url, invalid)).StatusCode);
        Assert.Empty(fake.Jobs);
        (await client.PostAsJsonAsync(url + "/check", settings)).EnsureSuccessStatusCode();
        Assert.Equal("probe.txt", Assert.Single(Assert.Single(fake.Jobs).Files).Key);
        Assert.Equal("off", (await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("settings").GetProperty("provider").GetString());
        (await client.PutAsJsonAsync(url, settings)).EnsureSuccessStatusCode();
        Assert.Equal(settings, (await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("settings").Deserialize<SandboxSettings>(JsonSerializerOptions.Web));
    }

    [Fact]
    public async Task Approval_is_bound_to_source_and_permissions_and_never_falls_back_to_host()
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, "demo")).FullName;
        var source = Path.Combine(root, "hello.py");
        File.WriteAllText(source, "print('original')");
        File.WriteAllText(Path.Combine(root, "appsettings.User.json"), "{}");
        File.WriteAllText(Path.Combine(root, ".env"), "secret");
        if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Path.Combine(root, "linked.py"), source);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agctor:Sandbox:SettingsPath"] = Path.Combine(_root, "policy.json"), ["Agctor:Coding:Root"] = _root
        }).Build();
        var fake = new TestSandboxProvider();
        var service = new SandboxService([fake], config);
        var checks = new ProjectChecks(new CodingWorkspace(config), service);
        SandboxApproval Ask() => checks.Prepare("Tester", "demo", "unit", null, default)!;
        Assert.Throws<InvalidOperationException>(() => Ask());
        var enabled = new SandboxSettings(fake.Id);
        service.Save(enabled);
        Assert.Equal(enabled, new SandboxService([fake], config).Read().Settings);
        Assert.Throws<InvalidOperationException>(() => checks.Prepare("Discussion", "demo", "test", null, default));
        var first = Ask();
        Assert.Equal(1, first.FileCount);
        File.WriteAllText(source, "print('changed')");
        await Assert.ThrowsAsync<InvalidOperationException>(() => checks.ExecuteAsync(first, null, default));
        var second = Ask();
        service.Save(enabled with { Tester = false });
        await Assert.ThrowsAsync<InvalidOperationException>(() => checks.ExecuteAsync(second, null, default));
        service.Save(enabled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => checks.ExecuteAsync(second, null, default));
        Assert.Empty(fake.Jobs);
        fake.Respond = async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new(0, "");
        };
        var running = checks.ExecuteAsync(Ask(), null, default);
        service.Save(new());
        await Assert.ThrowsAsync<InvalidOperationException>(() => running.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("hello.py", Assert.Single(Assert.Single(fake.Jobs).Files).Key);
        Assert.Equal("print('changed')", File.ReadAllText(source));
    }

    [Fact]
    public async Task Missing_runtime_and_corrupt_settings_cannot_execute_the_test_on_the_host()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "sample")).FullName;
        var marker = Path.Combine(project, "host-marker");
        File.WriteAllText(Path.Combine(project, "test_guard.py"), "open('host-marker', 'w').close()");
        var path = Path.Combine(_root, "settings.json");
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agctor:Sandbox:SettingsPath"] = path, ["Agctor:Coding:Root"] = _root,
            ["Agctor:Sandbox:Executables:microsandbox"] = Path.Combine(_root, "missing")
        }).Build();
        var service = new SandboxService([new MicrosandboxProvider(config)], config);
        service.Save(new("microsandbox"));
        var checks = new ProjectChecks(new CodingWorkspace(config), service);
        var approval = checks.Prepare("Tester", "sample", "unit", null, default)!;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => checks.ExecuteAsync(approval, null, default));
        Assert.Contains("Install msb", error.Message);
        Assert.False(File.Exists(marker));
        File.WriteAllText(path, "{");
        Assert.Throws<InvalidOperationException>(() => service.Read());
        await Assert.ThrowsAsync<InvalidOperationException>(() => checks.ExecuteAsync(approval, null, default));
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Local_providers_forward_a_tar_snapshot_with_fixed_isolation_flags_and_cleanup()
    {
        if (OperatingSystem.IsWindows()) return;
        var cli = Path.Combine(_root, "cli");
        File.WriteAllText(cli, """
            #!/bin/sh
            set -eu
            base=$(dirname "$0")
            case " $* " in
              *" rm "*) printf '%s\n' "$@" > "$base/remove"; exit 0 ;;
            esac
            printf '%s\n' "$@" > "$base/args"
            test -z "${HTTP_PROXY:-}"
            test -z "${HTTPS_PROXY:-}"
            tar -xOf - probe.txt
            """);
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agctor:Sandbox:Executables:microsandbox"] = cli,
            ["Agctor:Sandbox:Executables:docker"] = cli
        }).Build();
        var service = new SandboxService([new MicrosandboxProvider(config), new DockerSandboxProvider(config)], config);
        foreach (var provider in service.Providers)
        {
            await service.CheckAsync(new(provider.Id), default);
            var args = File.ReadAllLines(Path.Combine(_root, "args"));
            Assert.Contains("65534:65534", args);
            Assert.Contains("/bin/sh", args);
            Assert.DoesNotContain("--privileged", args);
            Assert.DoesNotContain("-v", args);
            var name = args[Array.IndexOf(args, "--name") + 1];
            Assert.StartsWith("agctor-", name);
            Assert.Contains(name, File.ReadAllLines(Path.Combine(_root, "remove")));
            if (provider.Id == "microsandbox")
            {
                Assert.Contains("--local", args);
                Assert.Contains("--no-net", args);
                Assert.Contains("never", args);
            }
            else
            {
                Assert.Contains("--network=none", args);
                Assert.Contains("--read-only", args);
                Assert.Contains("--cap-drop=ALL", args);
                Assert.Contains("--pull=never", args);
            }
        }
    }

    [Fact]
    public async Task Setup_uses_only_local_dashboard_and_curated_images_and_does_not_grant_agent_access()
    {
        if (OperatingSystem.IsWindows()) return;
        var cli = Path.Combine(_root, "msb");
        File.WriteAllText(cli, """
            #!/bin/sh
            set -eu
            cd "$(dirname "$0")"
            echo "$*" >> calls
            case "$*" in
              --version) echo 'msb 0.8.5' ;;
              doctor) exit 0 ;;
              "image inspect --format json python:3.12-slim") test -f cache ;;
              "image pull --quiet python:3.12-slim") touch cache ;;
              "--local run "*) tar -xOf - probe.txt ;;
              "--local rm --force "*) exit 0 ;;
              *) exit 9 ;;
            esac
            """);
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Sandbox:Executables:microsandbox"] = cli,
                ["Agctor:Sandbox:SettingsPath"] = Path.Combine(_root, "sandbox.json")
            })));
        using var client = app.CreateClient();
        const string url = "/api/sandbox/microsandbox";
        Assert.Contains("sb-install", await client.GetStringAsync("/Dashboard"));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(url + "/install", null)).StatusCode);
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        client.DefaultRequestHeaders.Add("Origin", "https://unrelated.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(url + "/prepare", new { image = "python:3.12-slim" })).StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        foreach (var image in new[] { "example.test/a:latest", "--help", "python:3.12-slim;env" })
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(url + "/prepare", new { image })).StatusCode);
        var calls = Path.Combine(_root, "calls");
        Assert.False(File.Exists(calls));
        var status = await client.GetFromJsonAsync<JsonElement>(url);
        Assert.True(status.GetProperty("runtime").GetProperty("installed").GetBoolean());
        Assert.False(status.GetProperty("runtime").GetProperty("canInstall").GetBoolean());
        Assert.Equal("msb 0.8.5", status.GetProperty("runtime").GetProperty("version").GetString());
        Assert.Equal(new[] { "--version", "doctor" }, File.ReadAllLines(calls));
        (await client.PostAsync(url + "/install", null)).EnsureSuccessStatusCode();
        var settings = new SandboxSettings("microsandbox");
        foreach (var cached in new[] { false, true })
        {
            var response = await client.PostAsJsonAsync(url + "/prepare", new { settings.Image });
            response.EnsureSuccessStatusCode();
            Assert.Equal(cached, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cached").GetBoolean());
        }
        (await client.PostAsJsonAsync("/api/sandbox/check", settings)).EnsureSuccessStatusCode();
        Assert.Single(File.ReadAllLines(calls), line => line.StartsWith("image pull ", StringComparison.Ordinal));
        Assert.Contains("python3 --version", File.ReadAllText(calls));
        Assert.False(File.Exists(Path.Combine(_root, "sandbox.json")));
    }

    [Fact]
    public async Task Setup_outlives_the_starting_tab_and_rejoins_the_same_job_until_completion_or_cancel()
    {
        if (OperatingSystem.IsWindows()) return;
        var cli = Path.Combine(_root, "msb");
        File.WriteAllText(cli, """
            #!/bin/sh
            set -eu
            cd "$(dirname "$0")"
            echo "$*" >> calls
            case "$*" in
              --version) echo 'msb 0.8.5' ;;
              doctor) exit 0 ;;
              "image inspect --format json python:3.12-slim") test -f cache ;;
              "image pull --quiet python:3.12-slim") touch started; while [ ! -f resume ]; do sleep 0.05; done; touch cache ;;
              "--local run "*) tar -xOf - probe.txt ;;
              "--local rm --force "*) exit 0 ;;
              *) exit 9 ;;
            esac
            """);
        File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, c) =>
            c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Sandbox:Executables:microsandbox"] = cli,
                ["Agctor:Sandbox:SettingsPath"] = Path.Combine(_root, "sandbox.json")
            })));
        const string url = "/api/sandbox/microsandbox/setup";
        var request = new MicrosandboxRequest(Guid.NewGuid(), new("microsandbox", Cpus: 3, Reviewer: true), false, true);
        using (var first = app.CreateClient())
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await first.PostAsJsonAsync(url, request)).StatusCode);
            first.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
            var invalid = request with { Settings = request.Settings with { Image = "other:custom" } };
            Assert.Equal(HttpStatusCode.BadRequest, (await first.PostAsJsonAsync(url, invalid)).StatusCode);
            using var disconnect = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await first.PostAsJsonAsync(url, request, disconnect.Token);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            disconnect.Cancel();
        }

        using var tab = app.CreateClient();
        tab.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        async Task<JsonElement> WaitFor(string key, string expected)
        {
            for (int i = 0; i < 200; i++)
            {
                var job = (await tab.GetFromJsonAsync<JsonElement>(url)).GetProperty("job");
                if (job.GetProperty(key).GetString() == expected) return job;
                Assert.True(job.GetProperty("active").GetBoolean(), job.ToString());
                await Task.Delay(40);
            }
            throw new TimeoutException(expected);
        }
        await WaitFor("stage", "cache");
        var overview = await tab.GetFromJsonAsync<JsonElement>("/api/sandbox");
        Assert.Equal("off", overview.GetProperty("settings").GetProperty("provider").GetString());
        Assert.Equal(request, overview.GetProperty("progress").GetProperty("job").GetProperty("request")
            .Deserialize<MicrosandboxRequest>(JsonSerializerOptions.Web));
        var detect = await tab.GetFromJsonAsync<JsonElement>("/api/sandbox/microsandbox");
        Assert.Equal("cache", detect.GetProperty("job").GetProperty("stage").GetString());
        var duplicate = await tab.PostAsJsonAsync(url, request with { Id = Guid.NewGuid() });
        var joined = (await duplicate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("job");
        Assert.Equal(request.Id, joined.GetProperty("request").GetProperty("id").GetGuid());
        File.WriteAllText(Path.Combine(_root, "resume"), "");
        var done = await WaitFor("status", "completed");
        Assert.False(done.GetProperty("active").GetBoolean());
        Assert.False(done.GetProperty("cached").GetBoolean());
        var replay = await tab.PostAsJsonAsync(url, request);
        Assert.Equal("completed", (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("job").GetProperty("status").GetString());
        var calls = File.ReadAllLines(Path.Combine(_root, "calls"));
        foreach (var command in new[] { "doctor", "image pull", "--local run", "--local rm" })
            Assert.Single(calls, line => line.StartsWith(command, StringComparison.Ordinal));

        File.Delete(Path.Combine(_root, "resume"));
        File.Delete(Path.Combine(_root, "cache"));
        var retry = request with { Id = Guid.NewGuid() };
        (await tab.PostAsJsonAsync(url, retry)).EnsureSuccessStatusCode();
        await WaitFor("stage", "cache");
        Assert.Equal(HttpStatusCode.Conflict, (await tab.PostAsync($"{url}/{request.Id}/cancel", null)).StatusCode);
        (await tab.PostAsync($"{url}/{retry.Id}/cancel", null)).EnsureSuccessStatusCode();
        await WaitFor("status", "cancelled");
        Assert.False(File.Exists(Path.Combine(_root, "sandbox.json")));
    }

    private sealed class ReleaseHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public async Task Managed_install_fails_closed_for_a_bad_hash_or_untrusted_redirect_and_preserves_overrides()
    {
        if (MicrosandboxInstaller.Current == null) return;
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agctor:Sandbox:RuntimeRoot"] = _root
        }).Build();
        var provider = new MicrosandboxProvider(config);
        var count = 0;
        using var http = new HttpClient(new ReleaseHandler(request =>
        {
            Assert.StartsWith("https://github.com/superradcompany/microsandbox/releases/download/v0.8.5/", request.RequestUri!.AbsoluteUri);
            count++;
            return count == 1 ? new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://untrusted.example/msb") } }
                : new(HttpStatusCode.OK) { Content = new StringContent("unexpected content") };
        }));
        var installer = new MicrosandboxInstaller(http, provider);
        if (provider.FindExecutable() == null)
        {
            Assert.Contains("destination", (await Assert.ThrowsAsync<InvalidOperationException>(() => installer.InstallAsync(default))).Message);
            Assert.Contains("SHA-256", (await Assert.ThrowsAsync<InvalidOperationException>(() => installer.InstallAsync(default))).Message);
            Assert.Equal(2, count);
            Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
        }
        config["Agctor:Sandbox:Executables:microsandbox"] = Path.Combine(_root, "unavailable");
        var setup = new MicrosandboxSetup(provider, installer, new SandboxService([provider], config));
        var blocked = await setup.StatusAsync(true, default);
        Assert.False(blocked.CanInstall);
        Assert.False(blocked.Installed);
        Assert.Contains("override", blocked.Issue);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public async Task Runtime_bundle_only_extracts_the_cli_and_firmware()
    {
        if (MicrosandboxInstaller.Current is not { } bundle) return;
        var cli = OperatingSystem.IsWindows() ? "msb.exe" : "msb";
        static MemoryStream Archive(params string[] names)
        {
            var stream = new MemoryStream();
            using (var zip = new System.IO.Compression.GZipStream(stream, System.IO.Compression.CompressionLevel.Fastest, true))
            using (var writer = new System.Formats.Tar.TarWriter(zip))
            {
                foreach (var name in names)
                    writer.WriteEntry(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, name)
                        { DataStream = new MemoryStream("sample"u8.ToArray()) });
            }
            stream.Position = 0;
            return stream;
        }
        using var invalid = Archive("../outside");
        await Assert.ThrowsAsync<InvalidDataException>(() => MicrosandboxInstaller.UnpackAsync(invalid, bundle, _root, default));
        using var valid = Archive(cli, bundle.Firmware);
        await MicrosandboxInstaller.UnpackAsync(valid, bundle, _root, default);
        Assert.Equal("sample", File.ReadAllText(Path.Combine(_root, "bin", cli)));
        Assert.Equal("sample", File.ReadAllText(Path.Combine(_root, "lib", bundle.Firmware)));
    }
}
