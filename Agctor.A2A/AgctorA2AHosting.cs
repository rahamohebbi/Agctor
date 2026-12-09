using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Agctor.A2A;

/// <summary>
/// Registers the A2A adapter next to <c>AddAgctor()</c>. This does not register actors.
/// Skills are read from the registry and agent types that AddAgctor already registered.
/// </summary>
public static class AgctorA2AServiceCollectionExtensions
{
    public static IServiceCollection AddAgctorA2A(
        this IServiceCollection services,
        Action<AgctorA2AOptions>? configure = null)
    {
        var options = new AgctorA2AOptions();
        configure?.Invoke(options);
        services.AddSingleton(options);
        services.AddSingleton<IAgctorA2AClient, AgctorA2AClient>();
        services.AddTransient<RemoteA2AActor>();
        return services;
    }
}

/// <summary>
/// Maps the well-known card and the JSON-RPC endpoint. Handlers throw until the spec is implemented.
/// </summary>
public static class AgctorA2AEndpointExtensions
{
    public static IEndpointRouteBuilder MapAgctorA2A(this IEndpointRouteBuilder endpoints)
    {
        var options = endpoints.ServiceProvider.GetService<AgctorA2AOptions>() ?? new AgctorA2AOptions();
        var path = string.IsNullOrWhiteSpace(options.JsonRpcPath) ? "/a2a" : options.JsonRpcPath;

        endpoints.MapGet("/.well-known/agent-card.json", (HttpContext _) =>
            throw new NotImplementedException(
                "R1: GET /.well-known/agent-card.json is not implemented. See docs/specs/a2a.md."));

        endpoints.MapPost(path, (HttpContext _) =>
            throw new NotImplementedException(
                "A2A JSON-RPC (SendMessage, SendStreamingMessage, GetTask, CancelTask) is not implemented. See docs/specs/a2a.md."));

        return endpoints;
    }
}
