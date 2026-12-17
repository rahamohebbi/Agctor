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
}
