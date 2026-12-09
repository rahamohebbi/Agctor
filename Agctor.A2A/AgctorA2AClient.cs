using AgctorSDK.Core.Interfaces;

namespace Agctor.A2A;

/// <summary>
/// Stub client. It keeps the HTTP client the host supplied and does not speak A2A yet.
/// </summary>
public sealed class AgctorA2AClient : IAgctorA2AClient
{
    private readonly HttpClient _http;

    public AgctorA2AClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public Task<AgctorRemoteCard> ResolveCardAsync(Uri agentCardUrl, CancellationToken cancellationToken = default)
    {
        _ = _http;
        throw new NotImplementedException(
            $"R9: resolving {agentCardUrl} is not implemented. See docs/specs/a2a.md.");
    }

    public Task<IMessageEnvelope> CallAsync(AgctorA2ACall call, CancellationToken cancellationToken = default)
    {
        _ = _http;
        throw new NotImplementedException(
            $"R10: calling {call.AgentCardUrl} is not implemented. See docs/specs/a2a.md.");
    }

    public IAsyncEnumerable<AgctorA2AStreamUpdate> StreamAsync(
        AgctorA2ACall call,
        CancellationToken cancellationToken = default)
    {
        _ = _http;
        throw new NotImplementedException(
            $"R11: streaming {call.AgentCardUrl} is not implemented. See docs/specs/a2a.md.");
    }
}
