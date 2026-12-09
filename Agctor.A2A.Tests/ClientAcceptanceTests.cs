using Agctor.A2A;
using Agctor.A2A.Tests.Remote;
using AgctorSDK.Core.Messages;
using Microsoft.AspNetCore.TestHost;

namespace Agctor.A2A.Tests;

/// <summary>
/// Client rules from docs/specs/a2a.md. The remote side is a real A2A test server.
/// The Agctor client and actor are still stubs, so these fail on missing behavior.
/// </summary>
public sealed class ClientAcceptanceTests
{
    [Fact(Timeout = 15000)]
    public async Task R9_Client_ResolvesRemoteAgentCardByUrl()
    {
        await using var remote = await RemoteEchoHost.StartAsync<MessageEchoAgent>();
        var http = remote.GetTestClient();
        var client = new AgctorA2AClient(http);

        var card = await client.ResolveCardAsync(http.BaseAddress!);

        card.Name.Should().Be("Remote Echo");
        card.ProtocolVersion.Should().Be("1.0");
        card.Skills.Should().Contain(skill => skill.Id == "echo");
    }

    [Fact(Timeout = 15000)]
    public async Task R10_Client_RemoteCall_ReturnsActorEnvelope()
    {
        await using var remote = await RemoteEchoHost.StartAsync<MessageEchoAgent>();
        var http = remote.GetTestClient();
        var actor = new RemoteA2AActor(new AgctorA2AClient(http));
        var request = AgctorEnvelopeBuilder.Request(
            "ping",
            senderId: "tester",
            receiverId: actor.Id,
            correlationId: "corr-r10",
            headers: new Dictionary<string, string>
            {
                [AgctorA2AHeaders.AgentCardUrl] = http.BaseAddress!.ToString()
            });

        var reply = await actor.ReceiveAsync(request);

        reply.GetMessageType().Should().Be(AgctorMessageTypes.Response);
        reply.Payload.ToString().Should().Be("echo:ping");
        reply.GetCorrelationId().Should().Be("corr-r10");
    }

    [Fact(Timeout = 15000)]
    public async Task R11_Client_ConsumesRemoteSseStream()
    {
        await using var remote = await RemoteEchoHost.StartAsync<StreamingEchoAgent>();
        var http = remote.GetTestClient();
        var client = new AgctorA2AClient(http);

        var updates = new List<AgctorA2AStreamUpdate>();
        await foreach (var update in client.StreamAsync(new AgctorA2ACall
        {
            AgentCardUrl = http.BaseAddress!,
            Text = "ping"
        }))
        {
            updates.Add(update);
        }

        updates.Select(update => update.State).Where(state => state != null)
            .Should().ContainInOrder("TASK_STATE_SUBMITTED", "TASK_STATE_WORKING", "TASK_STATE_COMPLETED");
        updates.Should().Contain(update => update.ArtifactText != null && update.ArtifactText.Contains("echo:ping"));
    }

    [Fact(Timeout = 15000)]
    public async Task R12_Client_RemoteFailedTask_ReturnsActorFailure()
    {
        await using var remote = await RemoteEchoHost.StartAsync<FailingRemoteAgent>();
        var http = remote.GetTestClient();
        var actor = new RemoteA2AActor(new AgctorA2AClient(http));
        var request = RemoteRequest(actor.Id, http.BaseAddress!, "corr-fail");

        var reply = await actor.ReceiveAsync(request).WaitAsync(TimeSpan.FromSeconds(3));

        reply.GetMessageType().Should().Be(AgctorMessageTypes.ErrorResponse);
        reply.Payload.ToString().Should().NotBeNullOrWhiteSpace();
        reply.GetCorrelationId().Should().Be("corr-fail");
    }

    [Fact(Timeout = 15000)]
    public async Task R12_Client_UnreachableRemote_ReturnsActorFailure()
    {
        var actor = new RemoteA2AActor(new AgctorA2AClient(new HttpClient()));
        var request = RemoteRequest(actor.Id, new Uri("http://127.0.0.1:9/"), "corr-down");

        var reply = await actor.ReceiveAsync(request).WaitAsync(TimeSpan.FromSeconds(3));

        reply.GetMessageType().Should().Be(AgctorMessageTypes.ErrorResponse);
        reply.Payload.ToString().Should().NotBeNullOrWhiteSpace();
        reply.GetCorrelationId().Should().Be("corr-down");
    }

    [Fact(Timeout = 15000)]
    public async Task R12_Client_TimedOutRemote_ReturnsActorFailure()
    {
        await using var remote = await RemoteEchoHost.StartAsync<SilentRemoteAgent>();
        var http = remote.GetTestClient();
        var actor = new RemoteA2AActor(new AgctorA2AClient(http));
        var request = RemoteRequest(actor.Id, http.BaseAddress!, "corr-slow", timeoutMs: 400);

        var reply = await actor.ReceiveAsync(request).WaitAsync(TimeSpan.FromSeconds(3));

        reply.GetMessageType().Should().Be(AgctorMessageTypes.ErrorResponse);
        reply.Payload.ToString().Should().NotBeNullOrWhiteSpace();
        reply.GetCorrelationId().Should().Be("corr-slow");
    }

    private static AgctorSDK.Core.Interfaces.IMessageEnvelope RemoteRequest(
        string receiverId,
        Uri cardUrl,
        string correlationId,
        int? timeoutMs = null)
    {
        var headers = new Dictionary<string, string>
        {
            [AgctorA2AHeaders.AgentCardUrl] = cardUrl.ToString()
        };
        if (timeoutMs != null)
        {
            headers[AgctorA2AHeaders.TimeoutMs] = timeoutMs.Value.ToString();
        }

        return AgctorEnvelopeBuilder.Request(
            "ping",
            senderId: "tester",
            receiverId: receiverId,
            correlationId: correlationId,
            headers: headers);
    }
}
