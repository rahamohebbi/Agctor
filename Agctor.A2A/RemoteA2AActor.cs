using AgctorSDK.Core.Interfaces;
using AgctorSDK.Core.Messages;

namespace Agctor.A2A;

/// <summary>
/// Actor that calls one remote A2A agent. Callers send an envelope; they do not
/// speak the protocol themselves. A remote failure is an error envelope.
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

    public async Task<IMessageEnvelope> ReceiveAsync(IMessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!envelope.Headers.TryGetValue(AgctorA2AHeaders.AgentCardUrl, out var cardUrl) || string.IsNullOrWhiteSpace(cardUrl))
            {
                return AgctorEnvelopeBuilder.Error(envelope, Id, "A2A-Agent-Card header is required.");
            }

            var call = new AgctorA2ACall
            {
                AgentCardUrl = new Uri(cardUrl),
                Text = envelope.Payload?.ToString() ?? string.Empty,
                SkillId = ReadSkill(envelope),
                TraceId = HeaderOrNull(envelope, AgctorA2AHeaders.TraceId),
                TraceParent = HeaderOrNull(envelope, AgctorA2AHeaders.TraceParent),
                Timeout = ReadTimeout(envelope)
            };

            if (_client is AgctorA2AClient concrete)
            {
                var reply = await concrete.InvokeAsync(call, cancellationToken);
                return reply.Ok
                    ? AgctorEnvelopeBuilder.Response(reply.Text, envelope, Id)
                    : AgctorEnvelopeBuilder.Error(envelope, Id, reply.Text);
            }

            return await _client.CallAsync(call, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or UriFormatException)
        {
            var reason = string.IsNullOrWhiteSpace(ex.Message) ? "Remote agent failed." : ex.Message;
            return AgctorEnvelopeBuilder.Error(envelope, Id, reason, ex);
        }
    }

    private static string? ReadSkill(IMessageEnvelope envelope)
    {
        if (envelope.Metadata.TryGetValue(AgctorA2AHeaders.SkillId, out var value) && value != null)
        {
            return value.ToString();
        }

        return envelope.Headers.TryGetValue(AgctorA2AHeaders.SkillId, out var header) ? header : null;
    }

    private static string? HeaderOrNull(IMessageEnvelope envelope, string name)
        => envelope.Headers.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static TimeSpan? ReadTimeout(IMessageEnvelope envelope)
    {
        return envelope.Headers.TryGetValue(AgctorA2AHeaders.TimeoutMs, out var raw)
            && int.TryParse(raw, out var milliseconds)
            && milliseconds > 0
                ? TimeSpan.FromMilliseconds(milliseconds)
                : null;
    }
}
