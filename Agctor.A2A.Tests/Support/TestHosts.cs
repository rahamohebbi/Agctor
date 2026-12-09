using Agctor.A2A;
using AgctorSDK.Core.DependencyInjection;
using AgctorSDK.Core.Interfaces;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Agctor.A2A.Tests.Support;

/// <summary>
/// In-process TestServer for the Agctor A2A gateway. Agents are registered on the
/// real <see cref="IAgentRegistry"/> after <c>AddAgctor()</c>.
/// </summary>
public sealed class AgctorA2AHarness : IAsyncDisposable
{
    private readonly WebApplication _app;

    private AgctorA2AHarness(WebApplication app, HttpClient client)
    {
        _app = app;
        Client = client;
    }

    public HttpClient Client { get; }

    public static async Task<AgctorA2AHarness> StartAsync(
        IReadOnlyList<IAgent>? agents = null,
        Action<AgctorA2AOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = Environments.Development;
        builder.WebHost.UseTestServer();
        builder.Services.AddAgctor();
        builder.Services.AddAgentRegistry();
        builder.Services.AddAgctorActivityTracking();
        configureServices?.Invoke(builder.Services);
        builder.Services.AddAgctorA2A(configure);

        var app = builder.Build();
        app.UseDeveloperExceptionPage();
        var registry = app.Services.GetRequiredService<IAgentRegistry>();
        foreach (var agent in agents ?? Array.Empty<IAgent>())
        {
            if (agent is ScriptedAgent scripted)
            {
                scripted.SupervisorLookup = () => app.Services.GetService<ITimeoutSupervisor>();
            }

            await registry.RegisterAgentAsync(agent);
        }

        app.MapAgctorA2A();
        await app.StartAsync();

        var client = app.GetTestClient();
        client.Timeout = TimeSpan.FromSeconds(8);
        return new AgctorA2AHarness(app, client);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
    }
}

/// <summary>Posts one JSON-RPC call and returns the raw body for assertions.</summary>
public static class JsonRpc
{
    public static async Task<HttpResponseMessage> PostAsync(HttpClient client, string method, object parameters, string? traceId = null)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/a2a")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = "1",
                method,
                @params = parameters
            })
        };
        if (!string.IsNullOrWhiteSpace(traceId))
        {
            message.Headers.TryAddWithoutValidation(AgctorA2AHeaders.TraceId, traceId);
        }

        return await client.SendAsync(message);
    }

    public static object UserMessage(string text, string? skillId = null, bool returnImmediately = false)
    {
        var message = new Dictionary<string, object?>
        {
            ["messageId"] = Guid.NewGuid().ToString("N"),
            ["role"] = "ROLE_USER",
            ["parts"] = new object[] { new { text } }
        };
        if (!string.IsNullOrWhiteSpace(skillId))
        {
            message["metadata"] = new Dictionary<string, string> { [AgctorA2AHeaders.SkillId] = skillId };
        }

        if (!returnImmediately)
        {
            return new { message };
        }

        return new
        {
            message,
            configuration = new { returnImmediately = true }
        };
    }
}
