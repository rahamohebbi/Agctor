using System.Collections.Concurrent;
using System.Text.Json;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace AgctorSDK.Host.Controllers;

[ApiController, LocalDashboard, Route("api/ollama"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class OllamaServersController(OllamaServers servers, IHttpClientFactory clients, IMemoryCache cache) : ControllerBase
{
    [HttpGet]
    public OllamaSettings Settings() => servers.Read();

    [HttpPost("servers")]
    public OllamaServer Add(OllamaServer server) => servers.Save(null, server.Name, server.Url);

    [HttpPut("servers/{id}")]
    public OllamaServer Update(string id, OllamaServer server) => servers.Save(id, server.Name, server.Url);

    [HttpDelete("servers/{id}")]
    public IActionResult Remove(string id)
    {
        servers.Remove(id);
        return NoContent();
    }

    [HttpPut("coding")]
    public IActionResult SetCoding(OllamaChoice choice)
    {
        servers.SetCoding(choice);
        return NoContent();
    }

    [HttpDelete("coding")]
    public IActionResult Inherit()
    {
        servers.SetCoding(null);
        return NoContent();
    }

    [HttpGet("servers/{id}/models")]
    public async Task<IActionResult> Models(string id, CancellationToken ct)
    {
        var server = servers.Read().Find(id);
        using var http = clients.CreateClient("OllamaDiscovery");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var installed = await OllamaModelCatalog.ReadTagsAsync(http, server.Url, deadline.Token);
            var excluded = new ConcurrentDictionary<string, bool>();
            await Parallel.ForEachAsync(installed, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (item, token) =>
                {
                    if (deadline.IsCancellationRequested) return;
                    var key = ("ollama-chat", id, item.Name, item.Digest);
                    if (!cache.TryGetValue(key, out bool completion))
                    {
                        try
                        {
                            var info = await ModelCapabilitiesService.InspectAtAsync(http, server.Url, item.Name, deadline.Token, allowUnknown: true);
                            completion = info.Completion;
                            if (item.Digest != null) cache.Set(key, completion, TimeSpan.FromMinutes(5));
                        }
                        catch (Exception ex) when (!token.IsCancellationRequested && ex is
                            HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
                        {
                            // Older proxies sometimes expose tags without /show. Keep their models selectable.
                            return;
                        }
                    }
                    if (!completion) excluded[item.Name] = true;
                });
            return Ok(new { models = installed.Where(m => !excluded.ContainsKey(m.Name)).Select(m => m.Name).Distinct() });
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return StatusCode(502, new { error = $"Cannot list models on {server.Name}. Check the server URL and connection." });
        }
    }
}
