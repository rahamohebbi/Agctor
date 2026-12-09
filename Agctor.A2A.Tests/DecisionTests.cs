using System.Net;
using System.Text.Json;
using Agctor.A2A;
using Agctor.A2A.Tests.Support;
using AgctorSDK.Core.Messages;

namespace Agctor.A2A.Tests;

/// <summary>
/// Extra checks for decisions that the locked acceptance tests do not cover.
/// </summary>
public sealed class DecisionTests
{
    [Fact(Timeout = 15000)]
    public async Task UnknownSkill_ReturnsInvalidParams_AndDoesNotCallTheRoot()
    {
        var root = new ScriptedAgent("root-skill", "Root", "First agent", null, ScriptedAgent.Mode.Echo);
        await using var host = await AgctorA2AHarness.StartAsync([root]);

        var response = await JsonRpc.PostAsync(host.Client, "SendMessage", JsonRpc.UserMessage("hello", skillId: "missing-skill"));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32602);
        root.LastCorrelationId.Should().BeNull();
    }

    [Fact(Timeout = 15000)]
    public async Task ListTasks_ReturnsUnsupportedOperation()
    {
        await using var host = await AgctorA2AHarness.StartAsync([new ScriptedAgent("root-skill", "Root", "First", null, ScriptedAgent.Mode.Echo)]);
        var response = await JsonRpc.PostAsync(host.Client, "ListTasks", new { });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32004);
    }

    [Fact(Timeout = 15000)]
    public async Task SubscribeToTask_ReturnsUnsupportedOperation()
    {
        await using var host = await AgctorA2AHarness.StartAsync([new ScriptedAgent("root-skill", "Root", "First", null, ScriptedAgent.Mode.Echo)]);
        var response = await JsonRpc.PostAsync(host.Client, "SubscribeToTask", new { id = "missing" });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32004);
    }

    [Fact(Timeout = 15000)]
    public async Task TraceParent_IsCopiedOntoTheActorEnvelope()
    {
        var root = new ScriptedAgent("root-skill", "Root", "First", null, ScriptedAgent.Mode.Echo);
        await using var host = await AgctorA2AHarness.StartAsync([root]);
        using var message = new HttpRequestMessage(HttpMethod.Post, "/a2a")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = "1",
                method = "SendMessage",
                @params = JsonRpc.UserMessage("hello")
            })
        };
        message.Headers.TryAddWithoutValidation("traceparent", "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        var response = await host.Client.SendAsync(message);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        root.LastTraceParent.Should().Be("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
    }

    [Fact(Timeout = 15000)]
    public async Task RemoteCall_ForwardsTraceIdAndTraceParent()
    {
        var handler = new TraceCaptureHandler();
        var http = new HttpClient(handler);
        var actor = new RemoteA2AActor(new AgctorA2AClient(http));
        var request = AgctorEnvelopeBuilder.Request(
            "ping",
            senderId: "tester",
            receiverId: actor.Id,
            correlationId: "corr-trace",
            headers: new Dictionary<string, string>
            {
                [AgctorA2AHeaders.AgentCardUrl] = "http://localhost/",
                [AgctorA2AHeaders.TraceId] = "trace-out",
                [AgctorA2AHeaders.TraceParent] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01"
            });

        var reply = await actor.ReceiveAsync(request);

        reply.GetMessageType().Should().Be(AgctorMessageTypes.Response);
        handler.TraceId.Should().Be("trace-out");
        handler.TraceParent.Should().Be("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
    }

    private sealed class TraceCaptureHandler : HttpMessageHandler
    {
        public string? TraceId { get; private set; }
        public string? TraceParent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/a2a", StringComparison.Ordinal))
            {
                TraceId = Header(request, AgctorA2AHeaders.TraceId);
                TraceParent = Header(request, AgctorA2AHeaders.TraceParent);
                return Task.FromResult(Json("""{"jsonrpc":"2.0","id":"1","result":{"message":{"parts":[{"text":"echo:ping"}]}}}"""));
            }

            return Task.FromResult(Json("""
                {
                  "name": "Remote Echo",
                  "description": "stub",
                  "supportedInterfaces": [
                    { "url": "http://localhost/a2a", "protocolBinding": "JSONRPC", "protocolVersion": "1.0" }
                  ],
                  "skills": [ { "id": "echo", "name": "Echo", "description": "stub" } ]
                }
                """));
        }

        private static string? Header(HttpRequestMessage request, string name)
            => request.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }
}
