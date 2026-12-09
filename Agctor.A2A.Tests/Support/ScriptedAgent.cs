using Agctor.A2A;
using AgctorSDK.Core.Interfaces;
using AgctorSDK.Core.Messages;

namespace Agctor.A2A.Tests.Support;

/// <summary>
/// Small in-memory agent the acceptance tests register through the real agent registry.
/// It is not an A2A type. The gateway is supposed to call <see cref="ReceiveAsync"/>.
/// </summary>
public sealed class ScriptedAgent : IAgent
{
    public enum Mode
    {
        Echo,
        HangWithPartial,
        HangUntilCanceled
    }

    private readonly Mode _mode;

    public ScriptedAgent(
        string id,
        string name,
        string description,
        string? parentAgentId,
        Mode mode)
    {
        Id = id;
        Name = name;
        Description = description;
        ParentAgentId = parentAgentId;
        _mode = mode;
    }

    /// <summary>
    /// Set by the test host so a hanging agent can store a partial result on the
    /// same supervisor the gateway registered.
    /// </summary>
    public Func<ITimeoutSupervisor?>? SupervisorLookup { get; set; }

    public string Id { get; }
    public string ActorType => nameof(ScriptedAgent);
    public ActorState State => ActorState.Active;
    public string? CurrentPrompt { get; private set; }
    public string? ParentAgentId { get; private set; }
    public IReadOnlyList<string> ChildAgentIds => Array.Empty<string>();
    public AgentStatus Status => AgentStatus.Idle;
    public string? Name { get; }
    public string? Description { get; }

    public string? LastCorrelationId { get; private set; }
    public string? LastTraceId { get; private set; }
    public string? LastTraceParent { get; private set; }
    public bool WasCanceled { get; private set; }

    public event EventHandler<ActorStateChangedEventArgs>? StateChanged { add { } remove { } }
    public event EventHandler<AgentStatusChangedEventArgs>? StatusChanged { add { } remove { } }
    public event EventHandler<ChildAgentSpawnedEventArgs>? ChildAgentSpawned { add { } remove { } }
    public event EventHandler<SubtaskCompletedEventArgs>? SubtaskCompleted { add { } remove { } }

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task ShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public void SetAgentFactory(IAgentFactory agentFactory) { }
    public void SetParentAgentId(string? parentAgentId) => ParentAgentId = parentAgentId;

    public Task ProcessPromptAsync(string prompt, CancellationToken cancellationToken = default)
    {
        CurrentPrompt = prompt;
        return Task.CompletedTask;
    }

    public Task<string> AssignSubtaskAsync(string subtaskPrompt, string? agentType = null, CancellationToken cancellationToken = default)
        => Task.FromResult("unused");

    public Task HandleSubtaskCompletionAsync(string childAgentId, object result, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public Task HandleSubtaskFailureAsync(string childAgentId, Exception error, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public async Task<IMessageEnvelope> ReceiveAsync(IMessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        LastCorrelationId = envelope.GetCorrelationId();
        envelope.Headers.TryGetValue(AgctorA2AHeaders.TraceId, out var trace);
        LastTraceId = trace;
        envelope.Headers.TryGetValue(AgctorA2AHeaders.TraceParent, out var traceParent);
        LastTraceParent = traceParent;
        var text = envelope.Payload?.ToString() ?? string.Empty;

        if (_mode == Mode.HangWithPartial)
        {
            var supervisor = SupervisorLookup?.Invoke();
            if (supervisor != null && !string.IsNullOrWhiteSpace(LastCorrelationId))
            {
                await supervisor.UpdateProgressAsync(
                    Id,
                    LastCorrelationId,
                    new AgentProgress(0.5, partialResults: "partial-hello", isActivelyProgressing: false),
                    cancellationToken);
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        if (_mode == Mode.HangUntilCanceled)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                WasCanceled = true;
                throw;
            }
        }

        return AgctorEnvelopeBuilder.Response("echo:" + text, envelope, Id);
    }
}
