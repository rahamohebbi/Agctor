using A2A;
using A2A.AspNetCore;
using RequestContext = A2A.RequestContext;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Agctor.A2A.Tests.Remote;

/// <summary>
/// Real A2A agent hosted in-process with the official SDK. Client tests point
/// <see cref="Agctor.A2A.AgctorA2AClient"/> at this server. The Agctor gateway is not this host.
/// </summary>
public static class RemoteEchoHost
{
    public static async Task<WebApplication> StartAsync<TAgent>()
        where TAgent : class, IAgentHandler
    {
        var builder = WebApplication.CreateBuilder();
        builder.Environment.EnvironmentName = Environments.Development;
        builder.WebHost.UseTestServer();

        var card = new AgentCard
        {
            Name = "Remote Echo",
            Description = "In-process A2A agent used by acceptance tests.",
            Version = "1.0.0",
            SupportedInterfaces =
            [
                new AgentInterface
                {
                    Url = "http://localhost/a2a",
                    ProtocolBinding = "JSONRPC",
                    ProtocolVersion = "1.0"
                }
            ],
            DefaultInputModes = ["text/plain"],
            DefaultOutputModes = ["text/plain"],
            Capabilities = new AgentCapabilities { Streaming = true, PushNotifications = false },
            Skills =
            [
                new AgentSkill
                {
                    Id = "echo",
                    Name = "Echo",
                    Description = "Repeats the user text.",
                    Tags = ["echo"]
                }
            ]
        };

        builder.Services.AddA2AAgent<TAgent>(card);
        var app = builder.Build();
        app.MapA2A("/a2a");
        app.MapWellKnownAgentCard(card);
        await app.StartAsync();
        return app;
    }
}

/// <summary>Returns one message. Used when the client only needs a finished reply.</summary>
public sealed class MessageEchoAgent : IAgentHandler
{
    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var responder = new MessageResponder(eventQueue, context.ContextId);
        await responder.ReplyAsync("echo:" + context.UserText, cancellationToken: cancellationToken);
    }
}

/// <summary>Emits submitted, working, an artifact, then completed.</summary>
public sealed class StreamingEchoAgent : IAgentHandler
{
    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        await updater.SubmitAsync(cancellationToken: cancellationToken);
        await updater.StartWorkAsync(cancellationToken: cancellationToken);
        await updater.AddArtifactAsync(
            [Part.FromText("echo:" + context.UserText)],
            cancellationToken: cancellationToken);
        await updater.CompleteAsync(cancellationToken: cancellationToken);
    }
}

/// <summary>Fails the task on purpose.</summary>
public sealed class FailingRemoteAgent : IAgentHandler
{
    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        await updater.SubmitAsync(cancellationToken: cancellationToken);
        await updater.FailAsync(cancellationToken: cancellationToken);
    }
}

/// <summary>Accepts the task and never finishes. The client must time out.</summary>
public sealed class SilentRemoteAgent : IAgentHandler
{
    public async Task ExecuteAsync(RequestContext context, AgentEventQueue eventQueue, CancellationToken cancellationToken)
    {
        var updater = new TaskUpdater(eventQueue, context.TaskId, context.ContextId);
        await updater.SubmitAsync(cancellationToken: cancellationToken);
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
