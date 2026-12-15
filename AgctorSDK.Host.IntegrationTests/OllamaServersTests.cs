using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Core.Ollama;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.Coding;
using AgctorSDK.Host.Services.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgctorSDK.Host.IntegrationTests;

[Collection("LlmStatic")]
public sealed class OllamaServersTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task Server_discovery_defaults_and_run_snapshots_remain_independent()
    {
        var previous = OllamaRuntimeConfiguration.GetDefaults();
        var vision = OllamaRuntimeConfiguration.GetVisionModel();
        var fallback = OllamaRuntimeConfiguration.GetVisionFallbackModels();
        var timeout = OllamaRuntimeConfiguration.GetVisionTimeoutSeconds();
        try
        {
            var transport = new Transport();
            var settingsPath = Path.Combine(_root, "profiles.json");
            var project = Directory.CreateDirectory(Path.Combine(_root, "projects", "demo"));
            File.WriteAllText(Path.Combine(project.FullName, "one.cs"), "public class One {}");
            File.WriteAllText(Path.Combine(project.FullName, "two.cs"), "public class Two {}");
            using var factory = new AgctorWebApplicationFactory();
            using var app = factory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Agctor:LLM:ServersPath"] = settingsPath,
                    ["Agctor:Coding:Root"] = project.Parent!.FullName,
                    ["Agctor:Coding:StorePath"] = Path.Combine(_root, "runs.db"),
                    ["Agctor:Coding:EmbeddingModel"] = "nomic-embed-text"
                }));
                builder.ConfigureServices(services =>
                {
                    services.AddSingleton<IOllamaModelCatalog>(new HostModels());
                    services.AddSingleton<ILlmUserSettingsService>(new NoDisk());
                    foreach (var name in new[] { "Coding", "OllamaDiscovery" })
                        services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => transport);
                });
            });
            using var client = app.CreateClient();
            OllamaRuntimeConfiguration.ConfigureDefaults("http://localhost:11434", "shared:latest");
            Assert.Contains("llm-set-default", await client.GetStringAsync("/Dashboard"));
            var page = await client.GetStringAsync("/Dashboard/CodeGraph");
            Assert.Contains("ollama-picker.js", page);
            Assert.Contains("op-server", page);
            Assert.Contains("<select id=\"llm-model-select\"", page);
            Assert.Contains("Ollama model</label>", page);
            Assert.DoesNotContain("llm-set-default", page);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/ollama")).StatusCode);
            client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
            var initial = await Settings();
            var local = initial.Servers.Single();
            Assert.Equal(initial.Application, initial.EffectiveCoding);
            var create = await client.PostAsJsonAsync("/api/ollama/servers",
                new { name = "Desktop", url = "https://desktop.example/ollama/" });
            create.EnsureSuccessStatusCode();
            var desktop = (await create.Content.ReadFromJsonAsync<OllamaServer>())!;
            Assert.Equal("https://desktop.example/ollama", desktop.Url);
            var endpoint = "/api/ollama/servers/" + desktop.Id;
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/ollama/servers",
                new { name = "Duplicate", url = desktop.Url })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/ollama/servers",
                new { name = "Credentials", url = "https://user:pw@desktop.example/" })).StatusCode);
            Assert.Equal(new[] { "shared:latest" }, await Models(local));
            Assert.Equal(new[] { "shared:latest" }, await Models(desktop));
            transport.AddTag = true;
            Assert.Contains("new-tag", await Models(desktop));
            Assert.DoesNotContain("new-tag", await Models(local));

            var code = new OllamaChoice(desktop.Id, "shared:latest");
            (await client.PutAsJsonAsync("/api/ollama/coding", code)).EnsureSuccessStatusCode();
            Assert.Equal(code, (await Settings()).EffectiveCoding);
            Assert.Equal(initial.Application, (await Settings()).Application);
            var fresh = new OllamaServers(app.Services.GetRequiredService<Microsoft.Extensions.Hosting.IHostEnvironment>(),
                app.Services.GetRequiredService<IConfiguration>());
            Assert.Equal(code, fresh.Read().Coding);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync(endpoint)).StatusCode);
            var request = new CodingRequest("demo", false, "Add a helper", null, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/coding/runs",
                request with { ServerId = "http://unregistered.example" })).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/coding/runs",
                request with { ServerId = local.Id })).StatusCode);
            var response = await client.PostAsJsonAsync("/api/coding/runs", request);
            response.EnsureSuccessStatusCode();
            var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
            await transport.Planning.Task.WaitAsync(TimeSpan.FromSeconds(10));
            (await client.PutAsJsonAsync("/api/ollama/coding", initial.Application)).EnsureSuccessStatusCode();
            (await client.DeleteAsync(endpoint)).EnsureSuccessStatusCode();
            transport.Resume.TrySetResult();
            var snapshot = await AwaitReview(id!);
            Assert.Equal(desktop, CodingState.Read(snapshot).Server);
            Assert.Equal("shared:latest", CodingState.Read(snapshot).Input.Model);
            Assert.Equal(new[] { "/ollama/api/embed", "/ollama/api/chat", "/ollama/api/chat" },
                transport.Work.Select(u => u.AbsolutePath));
            Assert.All(transport.Work, u => Assert.Equal("desktop.example", u.Host));
            (await client.PostAsJsonAsync($"/api/coding/runs/{id}/cancel", new { })).EnsureSuccessStatusCode();

            var again = await client.PostAsJsonAsync("/api/ollama/servers", desktop);
            again.EnsureSuccessStatusCode();
            (await client.PutAsJsonAsync("/api/ollama/application", code)).EnsureSuccessStatusCode();
            Assert.Equal(code, (await Settings()).Application);
            Assert.Equal(initial.Application, (await Settings()).EffectiveCoding);
            (await client.DeleteAsync("/api/ollama/coding")).EnsureSuccessStatusCode();
            Assert.Equal(code, (await Settings()).EffectiveCoding);

            var perRun = await client.PostAsJsonAsync("/api/coding/runs",
                request with { RequestId = Guid.NewGuid().ToString(), Model = "local", ServerId = local.Id });
            perRun.EnsureSuccessStatusCode();
            var second = (await perRun.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
            var custom = CodingState.Read(await AwaitReview(second!));
            Assert.Equal(local.Id, custom.Server!.Id);
            Assert.Equal("local", custom.Input.Model);
            Assert.Equal("localhost", transport.Work.Last().Host);
            Assert.Equal(code, (await Settings()).EffectiveCoding);

            async Task<OllamaSettings> Settings() => (await client.GetFromJsonAsync<OllamaSettings>("/api/ollama"))!;
            async Task<string[]> Models(OllamaServer server) =>
                (await client.GetFromJsonAsync<JsonElement>($"/api/ollama/servers/{server.Id}/models"))
                    .GetProperty("models").Deserialize<string[]>()!;
            async Task<AgentRun> AwaitReview(string runId)
            {
                for (int i = 0; i < 150; i++)
                {
                    var result = await client.GetFromJsonAsync<JsonElement>("/api/coding/runs/" + runId);
                    var run = result.GetProperty("run").Deserialize<AgentRun>(JsonSerializerOptions.Web)!;
                    Assert.False(run.IsTerminal, run.Summary);
                    if (run.Status == "waiting") return run;
                    await Task.Delay(50);
                }
                throw new TimeoutException("No review checkpoint.");
            }
        }
        finally
        {
            OllamaRuntimeConfiguration.ConfigureDefaults(previous.Url, previous.Model);
            OllamaRuntimeConfiguration.ConfigureVision(vision, fallback, timeout);
        }
    }

    private sealed class HostModels : IOllamaModelCatalog
    {
        public Task<IReadOnlyList<OllamaModelListItem>> ListLocalModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OllamaModelListItem>>([new() { Name = "shared:latest" }]);
    }
    private sealed class NoDisk : ILlmUserSettingsService
    {
        public Task PersistDefaultModelAsync(string model, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Transport : HttpMessageHandler
    {
        public bool AddTag;
        public readonly ConcurrentQueue<Uri> Work = new();
        public readonly TaskCompletionSource Planning = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.EndsWith("/tags"))
            {
                var tags = new List<string> { "shared:latest", "embedding" };
                if (AddTag && uri.Host == "desktop.example") tags.Add("new-tag");
                return Ok(new { models = tags.Select(name => new { name, digest = name }) });
            }
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (uri.AbsolutePath.EndsWith("/show"))
                return Ok(new { capabilities = new[] { body.GetProperty("model").GetString() == "embedding" ? "embedding" : "completion" } });
            Work.Enqueue(uri);
            if (uri.AbsolutePath.EndsWith("/embed"))
                return Ok(new { embeddings = Enumerable.Repeat(new[] { 1f, 0f }, body.GetProperty("input").GetArrayLength()) });
            Planning.TrySetResult();
            await Resume.Task.WaitAsync(ct);
            var content = ++_calls % 2 == 1
                ? """{"summary":"New helper","files":[{"path":"Helper.cs","instruction":"Create Helper"}]}"""
                : """{"edits":[{"search":"","replace":"public class Helper {}"}]}""";
            return Ok(new { message = new { content } });
        }
        private static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
