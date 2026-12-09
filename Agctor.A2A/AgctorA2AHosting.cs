using A2A;
using A2A.AspNetCore;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agctor.A2A;

/// <summary>
/// Registers the A2A adapter next to AddAgctor(). Skills are read from that registration.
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
        services.TryAddSingleton<AgctorA2ATimeoutSupervisor>();
        services.TryAddSingleton<AgctorSDK.Core.Interfaces.ITimeoutSupervisor>(sp => sp.GetRequiredService<AgctorA2ATimeoutSupervisor>());
        services.AddSingleton<InMemoryTaskStore>();
        services.AddSingleton<AgctorA2ACatalog>();
        services.AddSingleton<AgctorA2AHandler>();
        services.AddSingleton<IA2ARequestHandler>(sp => sp.GetRequiredService<AgctorA2AHandler>());
        services.AddHttpClient(AgctorA2AClient.HttpName);
        services.AddSingleton<IAgctorA2AClient>(sp =>
            new AgctorA2AClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(AgctorA2AClient.HttpName)));
        services.AddTransient<RemoteA2AActor>();
        return services;
    }
}

/// <summary>
/// Maps the well-known card and the JSON-RPC endpoint through the official A2A SDK.
/// </summary>
public static class AgctorA2AEndpointExtensions
{
    public static IEndpointRouteBuilder MapAgctorA2A(this IEndpointRouteBuilder endpoints)
    {
        var options = endpoints.ServiceProvider.GetService<AgctorA2AOptions>() ?? new AgctorA2AOptions();
        var path = string.IsNullOrWhiteSpace(options.JsonRpcPath) ? "/a2a" : options.JsonRpcPath;
        var catalog = endpoints.ServiceProvider.GetRequiredService<AgctorA2ACatalog>();
        var handler = endpoints.ServiceProvider.GetRequiredService<IA2ARequestHandler>();
        var card = catalog.CreateCard(InterfaceUrl(null, path));

        var cardEndpoint = endpoints.MapWellKnownAgentCard(card);
        cardEndpoint.AddEndpointFilter(async (context, next) =>
        {
            await catalog.RefreshAsync(card, InterfaceUrl(context.HttpContext, path), context.HttpContext.RequestAborted);
            return await next(context);
        });

        var rpc = endpoints.MapA2A(handler, path);
        rpc.AddEndpointFilter(async (context, next) =>
        {
            using (AgctorA2ATrace.Begin(context.HttpContext.Request))
            {
                return await next(context);
            }
        });

        return endpoints;
    }

    private static string InterfaceUrl(HttpContext? http, string path)
    {
        if (http == null)
        {
            return "http://127.0.0.1" + path;
        }

        return $"{http.Request.Scheme}://{http.Request.Host}{path}";
    }
}
