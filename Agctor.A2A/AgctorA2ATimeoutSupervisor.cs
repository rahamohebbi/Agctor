using System.Collections.Concurrent;
using AgctorSDK.Core.Interfaces;
using AgctorSDK.Core.Messages;

namespace Agctor.A2A;

/// <summary>
/// Small timeout supervisor for A2A calls. It remembers the latest progress so a
/// timed-out call can return that partial result without waiting for a grace period.
/// The gateway still owns the clock.
/// </summary>
public sealed class AgctorA2ATimeoutSupervisor : ITimeoutSupervisor
{
    private readonly ConcurrentDictionary<string, AgentProgress> _progress = new();

    public string Id => "a2a-timeout-supervisor";

    public string ActorType => nameof(AgctorA2ATimeoutSupervisor);

    public ActorState State => ActorState.Active;

    public event EventHandler<ActorStateChangedEventArgs>? StateChanged
    {
        add { }
        remove { }
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task ShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IMessageEnvelope> ReceiveAsync(IMessageEnvelope envelope, CancellationToken cancellationToken = default)
        => Task.FromResult<IMessageEnvelope>(envelope);

    public Task RegisterTimeoutAsync(string agentId, string operationId, AgentContext context, CancellationToken cancellationToken = default)
    {
        _ = context;
        _ = cancellationToken;
        _progress.TryAdd(Key(agentId, operationId), new AgentProgress(0));
        return Task.CompletedTask;
    }

    public Task CancelTimeoutAsync(string agentId, string operationId, CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        _progress.TryRemove(Key(agentId, operationId), out _);
        return Task.CompletedTask;
    }

    public Task UpdateProgressAsync(string agentId, string operationId, AgentProgress progress, CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        _progress[Key(agentId, operationId)] = progress;
        return Task.CompletedTask;
    }

    public Task CheckTimeoutAsync(string agentId, string operationId, CancellationToken cancellationToken = default)
    {
        _ = agentId;
        _ = operationId;
        _ = cancellationToken;
        return Task.CompletedTask;
    }

    /// <summary>Latest partial result stored for this operation, if the actor reported one.</summary>
    public object? GetPartial(string agentId, string operationId)
    {
        return _progress.TryGetValue(Key(agentId, operationId), out var progress)
            ? progress.PartialResults
            : null;
    }

    private static string Key(string agentId, string operationId) => agentId + "\n" + operationId;
}
