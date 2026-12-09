namespace Agctor.A2A;

/// <summary>
/// Talks to a remote A2A agent. HTTP always uses the <see cref="HttpClient"/>
/// given to <see cref="AgctorA2AClient"/>, so tests can pass an in-process server client.
/// </summary>
public interface IAgctorA2AClient
{
    /// <summary>Reads <c>/.well-known/agent-card.json</c> under <paramref name="agentCardUrl"/>.</summary>
    Task<AgctorRemoteCard> ResolveCardAsync(Uri agentCardUrl, CancellationToken cancellationToken = default);

    /// <summary>Sends one message and returns the remote reply as an actor envelope.</summary>
    Task<AgctorSDK.Core.Interfaces.IMessageEnvelope> CallAsync(
        AgctorA2ACall call,
        CancellationToken cancellationToken = default);

    /// <summary>Reads <c>SendStreamingMessage</c> SSE events until the task is terminal.</summary>
    IAsyncEnumerable<AgctorA2AStreamUpdate> StreamAsync(
        AgctorA2ACall call,
        CancellationToken cancellationToken = default);
}
