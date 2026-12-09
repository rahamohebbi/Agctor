using AgctorSDK.Core.Interfaces;

namespace Agctor.A2A;

/// <summary>
/// Actor that calls one remote A2A agent. Callers send an envelope; they do not
/// call the protocol themselves. The runtime stays unaware of A2A.
/// </summary>
public sealed class RemoteA2AActor : IActor
{
    private readonly IAgctorA2AClient _client;

    public RemoteA2AActor(IAgctorA2AClient client, string? id = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        Id = string.IsNullOrWhiteSpace(id) ? "remote-a2a" : id;
    }

    public string Id { get; }

    public string ActorType => nameof(RemoteA2AActor);

    public ActorState State => ActorState.Active;

    public event EventHandler<ActorStateChangedEventArgs>? StateChanged
    {
        add { }
        remove { }
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task ShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IMessageEnvelope> ReceiveAsync(IMessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        // The client is stored for the real implementation. The stub fails on purpose.
        _ = _client;
        _ = envelope;
        throw new NotImplementedException(
            "R10/R12: RemoteA2AActor does not call remote agents yet. See docs/specs/a2a.md.");
    }
}
