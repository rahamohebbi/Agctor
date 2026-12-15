using System.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace AgctorSDK.Host.IntegrationTests;

/// <summary>
/// Isolated <c>Agctor:Scenarios:UserFile</c> in temp storage so parallel tests do not race on the
/// repo's <c>Config/agctor-scenarios.user.json</c> (fixes flaky scenario catalog CRUD / flow tests).
/// </summary>
public class AgctorWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _tempDir;
    private readonly string _userCatalogPath;

    public AgctorWebApplicationFactory()
    {
        // Parallel Host ITs create many WebApplicationFactory hosts; default JSON
        // reload watchers hit Linux's 128 inotify-instance cap on GitHub runners.
        Environment.SetEnvironmentVariable("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE", "false");
        Environment.SetEnvironmentVariable("DOTNET_USE_POLLING_FILE_WATCHER", "1");

        _tempDir = Path.Combine(Path.GetTempPath(), "agctor-host-itest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _userCatalogPath = Path.Combine(_tempDir, "agctor-scenarios.user.json");
        File.WriteAllText(_userCatalogPath, "{\"version\":1,\"scenarios\":[]}");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Coding:StorePath"] = Path.Combine(_tempDir, "coding.db"),
                ["Agctor:LLM:ServersPath"] = Path.Combine(_tempDir, "ollama-servers.json"),
                ["Agctor:Scenarios:UserFile"] = _userCatalogPath
            });
        });
    }

    protected override void Dispose(bool disposing)
    {
        try
        {
            if (disposing && Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Ignore locked files on CI; temp cleanup is best-effort.
        }

        base.Dispose(disposing);
    }
}
