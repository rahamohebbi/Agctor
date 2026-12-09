using System.Net;
using System.Text.Json;
using Agctor.A2A.Tests.Support;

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
}
