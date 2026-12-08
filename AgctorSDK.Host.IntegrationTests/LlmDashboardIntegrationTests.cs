using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Core.Agents;
using AgctorSDK.Host.Models;
using AgctorSDK.Host.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AgctorSDK.Host.IntegrationTests;

[Collection("LlmStatic")]
public class LlmDashboardIntegrationTests : IClassFixture<AgctorWebApplicationFactory>
{
    private readonly AgctorWebApplicationFactory _factory;

    public LlmDashboardIntegrationTests(AgctorWebApplicationFactory factory) => _factory = factory;

    private static HttpClient CreateClient(
        AgctorWebApplicationFactory factory,
        IReadOnlyList<OllamaModelListItem>? catalog = null,
        bool noopUserSettings = false,
        IReadOnlyList<OllamaRunningModelItem>? running = null)
    {
        var items = catalog ?? new[]
        {
            new OllamaModelListItem { Name = "model-a:latest", ParameterSize = "8B", QuantizationLevel = "Q4_K_M" },
            new OllamaModelListItem { Name = "model-b:latest", ParameterSize = "27B", QuantizationLevel = "Q4_K_M" }
        };

        return factory.WithWebHostBuilder(b =>
        {
            b.ConfigureTestServices(services =>
            {
                services.AddSingleton<IOllamaModelCatalog>(_ => new FakeOllamaCatalog(items, running ?? Array.Empty<OllamaRunningModelItem>()));
                if (noopUserSettings)
                    services.AddSingleton<ILlmUserSettingsService>(_ => new NoOpLlmUserSettings());
            });
        }).CreateClient();
    }

    [Fact]
    public async Task GetModels_ReturnsOk_WithFakeCatalog()
    {
        var client = CreateClient(_factory);
        var response = await client.GetAsync("/api/Llm/models");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = await response.Content.ReadFromJsonAsync<LlmModelsResponse>();
        dto.Should().NotBeNull();
        dto!.Models.Should().HaveCount(2);
        dto.Models.Select(m => m.Name).Should().Contain(new[] { "model-a:latest", "model-b:latest" });
    }

    [Fact]
    public async Task PutDefaultModel_UpdatesConfigDto_And_RestoresStaticDefaults()
    {
        var prevUrl = LLMAgent.GetConfiguredOllamaApiUrl();
        var prevModel = LLMAgent.GetConfiguredDefaultModel();
        try
        {
            LLMAgent.ConfigureDefaults(prevUrl, "mistral");

            var client = CreateClient(_factory, noopUserSettings: true);
            var put = await client.PutAsJsonAsync("/api/Llm/default-model", new LlmDefaultModelRequest { Model = "model-b:latest" });
            put.StatusCode.Should().Be(HttpStatusCode.OK);
            var putBody = await put.Content.ReadFromJsonAsync<SetLlmDefaultModelResponse>();
            putBody.Should().NotBeNull();
            putBody!.Warning.Should().BeNull();

            LLMAgent.GetConfiguredDefaultModel().Should().Be("model-b:latest");

            var cfg = await client.GetFromJsonAsync<JsonElement>("/api/Config");
            cfg.GetProperty("llm").GetProperty("defaultModel").GetString().Should().Be("model-b:latest");
        }
        finally
        {
            LLMAgent.ConfigureDefaults(prevUrl, prevModel);
        }
    }

    [Fact]
    public async Task PutDefaultModel_WhenModelMissingFromCatalog_ReturnsWarning()
    {
        var prevUrl = LLMAgent.GetConfiguredOllamaApiUrl();
        var prevModel = LLMAgent.GetConfiguredDefaultModel();
        try
        {
            LLMAgent.ConfigureDefaults(prevUrl, "mistral");
            var catalog = new[] { new OllamaModelListItem { Name = "only-one:latest" } };
            var client = CreateClient(_factory, catalog, noopUserSettings: true);

            var put = await client.PutAsJsonAsync("/api/Llm/default-model", new LlmDefaultModelRequest { Model = "ghost:latest" });
            put.StatusCode.Should().Be(HttpStatusCode.OK);
            var putBody = await put.Content.ReadFromJsonAsync<SetLlmDefaultModelResponse>();
            putBody!.Warning.Should().NotBeNullOrWhiteSpace();

            LLMAgent.GetConfiguredDefaultModel().Should().Be("ghost:latest");
        }
        finally
        {
            LLMAgent.ConfigureDefaults(prevUrl, prevModel);
        }
    }

    [Fact]
    public async Task RuntimeEndpoints_ListRunningModels_And_HotSwapHostAndModelsWithoutReboot()
    {
        var prevUrl = LLMAgent.GetConfiguredOllamaApiUrl();
        var prevModel = LLMAgent.GetConfiguredDefaultModel();
        var prevVision = AgctorSDK.Core.Ollama.OllamaRuntimeConfiguration.GetVisionModel();
        var prevFallbacks = AgctorSDK.Core.Ollama.OllamaRuntimeConfiguration.GetVisionFallbackModels();
        var prevTimeout = AgctorSDK.Core.Ollama.OllamaRuntimeConfiguration.GetVisionTimeoutSeconds();
        try
        {
            LLMAgent.ConfigureDefaults("http://127.0.0.1:11434", "gemma4:latest");
            AgctorSDK.Core.Ollama.OllamaRuntimeConfiguration.ConfigureVision("gemma4:31b", prevFallbacks, prevTimeout);

            var desktopCatalog = new[]
            {
                new OllamaModelListItem { Name = "qwen3:32b", ParameterSize = "32B", QuantizationLevel = "Q4_K_M" },
                new OllamaModelListItem { Name = "qwen2.5vl:7b", ParameterSize = "7B", QuantizationLevel = "Q4_K_M", Families = new[] { "qwen25vl", "clip" } }
            };
            var desktopRunning = new[]
            {
                new OllamaRunningModelItem { Name = "qwen3:32b", Size = 20_000_000_000L, SizeVram = 20_000_000_000L, ContextLength = 16384 }
            };

            var client = CreateClient(_factory, desktopCatalog, noopUserSettings: true, running: desktopRunning);

            var getResp = await client.GetFromJsonAsync<LlmRuntimeStatusResponse>("/api/Llm/runtime");
            getResp.Should().NotBeNull();
            getResp!.Reachable.Should().BeTrue();
            getResp.RunningModels.Should().ContainSingle(m => m.Name == "qwen3:32b" && m.ContextLength == 16384);
            getResp.InstalledModels.Should().HaveCount(2);

            var putResp = await client.PutAsJsonAsync("/api/Llm/runtime", new UpdateLlmRuntimeRequest
            {
                OllamaApiUrl = "http://desktop.tailnet.ts.net:11434/",
                DefaultModel = "qwen3:32b"
            });
            putResp.StatusCode.Should().Be(HttpStatusCode.OK);
            var updated = await putResp.Content.ReadFromJsonAsync<LlmRuntimeStatusResponse>();
            updated.Should().NotBeNull();
            updated!.OllamaApiUrl.Should().Be("http://desktop.tailnet.ts.net:11434");
            updated.DefaultModel.Should().Be("qwen3:32b");
            // Missing gemma4:31b on desktop host automatically aligns to the active installed model!
            updated.VisionModel.Should().Be("qwen3:32b");
            LLMAgent.GetConfiguredOllamaApiUrl().Should().Be("http://desktop.tailnet.ts.net:11434");
            LLMAgent.GetConfiguredDefaultModel().Should().Be("qwen3:32b");

            // Preserves Cynelo /ollama bridge URL when AGCTOR was launched in bridge mode.
            LLMAgent.ConfigureDefaults("http://127.0.0.1:5080/ollama", "qwen3:32b");
            var bridgeResp = await client.PutAsJsonAsync("/api/Llm/runtime", new UpdateLlmRuntimeRequest
            {
                OllamaApiUrl = "http://another-desktop:11434",
                DefaultModel = "qwen2.5vl:7b",
                VisionModel = "qwen2.5vl:7b",
                PreserveBridgeUrl = true
            });
            bridgeResp.StatusCode.Should().Be(HttpStatusCode.OK);
            LLMAgent.GetConfiguredOllamaApiUrl().Should().Be("http://127.0.0.1:5080/ollama");
            LLMAgent.GetConfiguredDefaultModel().Should().Be("qwen2.5vl:7b");
            AgctorSDK.Core.Ollama.OllamaRuntimeConfiguration.GetVisionModel().Should().Be("qwen2.5vl:7b");
        }
        finally
        {
            LLMAgent.ConfigureDefaults(prevUrl, prevModel);
            AgctorSDK.Core.Ollama.OllamaRuntimeConfiguration.ConfigureVision(prevVision, prevFallbacks, prevTimeout);
        }
    }

    private sealed class FakeOllamaCatalog : IOllamaModelCatalog
    {
        private readonly IReadOnlyList<OllamaModelListItem> _items;
        private readonly IReadOnlyList<OllamaRunningModelItem> _running;

        public FakeOllamaCatalog(IReadOnlyList<OllamaModelListItem> items, IReadOnlyList<OllamaRunningModelItem>? running = null)
        {
            _items = items;
            _running = running ?? Array.Empty<OllamaRunningModelItem>();
        }

        public Task<IReadOnlyList<OllamaModelListItem>> ListLocalModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_items);

        public Task<IReadOnlyList<OllamaRunningModelItem>> ListRunningModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_running);
    }

    private sealed class NoOpLlmUserSettings : ILlmUserSettingsService
    {
        public Task PersistDefaultModelAsync(string model, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
