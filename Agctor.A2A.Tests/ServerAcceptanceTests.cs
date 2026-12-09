using System.Net;
using System.Text.Json;
using Agctor.A2A.Tests.Support;
using AgctorSDK.Core.DependencyInjection;

namespace Agctor.A2A.Tests;

/// <summary>
/// Server rules from docs/specs/a2a.md. These call the public gateway and fail until it is built.
/// </summary>
public sealed class ServerAcceptanceTests
{
    private static ScriptedAgent RootEcho() => new(
        "root-skill",
        "Root",
        "First agent",
        parentAgentId: null,
        ScriptedAgent.Mode.Echo);

    private static ScriptedAgent ChildEcho() => new(
        "child-skill",
        "Child",
        "Second agent",
        parentAgentId: "root-skill",
        ScriptedAgent.Mode.Echo);

    [Fact(Timeout = 15000)]
    public async Task R1_AgentCard_IsValidV1_AndListsRegisteredSkills()
    {
        var root = RootEcho();
        await using var host = await AgctorA2AHarness.StartAsync([root]);

        var response = await host.Client.GetAsync("/.well-known/agent-card.json");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "card body: {0}", body);

        var card = JsonDocument.Parse(body).RootElement;
        card.GetProperty("name").GetString().Should().NotBeNullOrWhiteSpace();
        card.GetProperty("description").GetString().Should().NotBeNullOrWhiteSpace();
        card.GetProperty("version").GetString().Should().NotBeNullOrWhiteSpace();
        card.GetProperty("defaultInputModes").EnumerateArray().Select(x => x.GetString()).Should().Contain("text/plain");
        card.GetProperty("defaultOutputModes").EnumerateArray().Select(x => x.GetString()).Should().Contain("text/plain");
        card.GetProperty("capabilities").GetProperty("streaming").GetBoolean().Should().BeTrue();
        card.GetProperty("capabilities").GetProperty("pushNotifications").GetBoolean().Should().BeFalse();
        card.TryGetProperty("securitySchemes", out _).Should().BeFalse();
        card.TryGetProperty("signatures", out _).Should().BeFalse();

        var iface = card.GetProperty("supportedInterfaces").EnumerateArray().First();
        iface.GetProperty("protocolBinding").GetString().Should().Be("JSONRPC");
        iface.GetProperty("protocolVersion").GetString().Should().Be("1.0");

        var skill = card.GetProperty("skills").EnumerateArray().Single();
        skill.GetProperty("id").GetString().Should().Be("root-skill");
        skill.GetProperty("name").GetString().Should().Be("Root");
        skill.GetProperty("description").GetString().Should().Be("First agent");
        skill.GetProperty("tags").EnumerateArray().Select(x => x.GetString()).Should().Contain("ScriptedAgent");
    }

    [Fact(Timeout = 15000)]
    public async Task R1_AgentCard_ListsRootAgentBeforeChild()
    {
        var child = ChildEcho();
        var root = RootEcho();
        await using var host = await AgctorA2AHarness.StartAsync([child, root]);

        var response = await host.Client.GetAsync("/.well-known/agent-card.json");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "card body: {0}", body);

        var ids = JsonDocument.Parse(body).RootElement
            .GetProperty("skills")
            .EnumerateArray()
            .Select(skill => skill.GetProperty("id").GetString())
            .ToList();

        ids.Should().ContainInOrder("root-skill", "child-skill");
    }

    [Fact(Timeout = 15000)]
    public async Task R1_AgentCard_ListsAgentType_WhenNoInstanceIsRegistered()
    {
        await using var host = await AgctorA2AHarness.StartAsync(
            agents: null,
            configureServices: services => services.AddAgentType<ScriptedAgent>("planner"));

        var response = await host.Client.GetAsync("/.well-known/agent-card.json");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "card body: {0}", body);

        var ids = JsonDocument.Parse(body).RootElement
            .GetProperty("skills")
            .EnumerateArray()
            .Select(skill => skill.GetProperty("id").GetString())
            .ToList();

        ids.Should().Contain("planner");
    }

    [Fact(Timeout = 15000)]
    public async Task R2_SendMessage_QuickAgent_ReturnsCompletedText()
    {
        var root = RootEcho();
        await using var host = await AgctorA2AHarness.StartAsync([root]);

        var response = await JsonRpc.PostAsync(host.Client, "SendMessage", JsonRpc.UserMessage("hello"));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "rpc body: {0}", body);

        var result = JsonDocument.Parse(body).RootElement.GetProperty("result").GetProperty("task");
        result.GetProperty("status").GetProperty("state").GetString().Should().Be("TASK_STATE_COMPLETED");
        body.Should().Contain("echo:hello");
        root.LastCorrelationId.Should().NotBeNullOrWhiteSpace();
    }

    [Fact(Timeout = 15000)]
    public async Task R2_SendMessage_TaskId_MatchesEnvelopeCorrelationId()
    {
        var root = RootEcho();
        await using var host = await AgctorA2AHarness.StartAsync([root]);

        var response = await JsonRpc.PostAsync(host.Client, "SendMessage", JsonRpc.UserMessage("hello"));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "rpc body: {0}", body);

        var taskId = JsonDocument.Parse(body).RootElement
            .GetProperty("result").GetProperty("task").GetProperty("id").GetString();

        taskId.Should().Be(root.LastCorrelationId);
    }

    [Fact(Timeout = 15000)]
    public async Task R2_GetTask_ReturnsTheCompletedTaskFromMemory()
    {
        var root = RootEcho();
        await using var host = await AgctorA2AHarness.StartAsync([root]);

        var sent = await JsonRpc.PostAsync(host.Client, "SendMessage", JsonRpc.UserMessage("hello"));
        var sentBody = await sent.Content.ReadAsStringAsync();
        sent.StatusCode.Should().Be(HttpStatusCode.OK, "rpc body: {0}", sentBody);
        var taskId = JsonDocument.Parse(sentBody).RootElement
            .GetProperty("result").GetProperty("task").GetProperty("id").GetString();

        var fetched = await JsonRpc.PostAsync(host.Client, "GetTask", new { id = taskId });
        var fetchedBody = await fetched.Content.ReadAsStringAsync();
        fetched.StatusCode.Should().Be(HttpStatusCode.OK, "rpc body: {0}", fetchedBody);
        var task = JsonDocument.Parse(fetchedBody).RootElement.GetProperty("result");
        task.GetProperty("id").GetString().Should().Be(taskId);
        task.GetProperty("status").GetProperty("state").GetString().Should().Be("TASK_STATE_COMPLETED");
        fetchedBody.Should().Contain("echo:hello");
    }

    [Fact(Timeout = 15000)]
    public async Task R2_TaskStore_IsMemoryOnly_NewHostReturnsTaskNotFound()
    {
        var root = RootEcho();
        string? taskId;
        await using (var first = await AgctorA2AHarness.StartAsync([root]))
        {
            var sent = await JsonRpc.PostAsync(first.Client, "SendMessage", JsonRpc.UserMessage("hello"));
            var sentBody = await sent.Content.ReadAsStringAsync();
            sent.StatusCode.Should().Be(HttpStatusCode.OK, "rpc body: {0}", sentBody);
            taskId = JsonDocument.Parse(sentBody).RootElement
                .GetProperty("result").GetProperty("task").GetProperty("id").GetString();
        }

        await using var second = await AgctorA2AHarness.StartAsync([RootEcho()]);
        var fetched = await JsonRpc.PostAsync(second.Client, "GetTask", new { id = taskId });
        var body = await fetched.Content.ReadAsStringAsync();
        JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(-32001);
    }

    [Fact(Timeout = 15000)]
    public async Task R3_GetTask_UnknownId_ReturnsTaskNotFound()
    {
        await using var host = await AgctorA2AHarness.StartAsync([RootEcho()]);

        var response = await JsonRpc.PostAsync(host.Client, "GetTask", new { id = "missing-task-id" });
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "rpc body: {0}", body);

        var error = JsonDocument.Parse(body).RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(-32001);
        error.GetProperty("message").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact(Timeout = 15000)]
    public async Task R4_SupervisorTimeout_ReturnsFailedTask_WithPartialArtifact()
    {
        var slow = new ScriptedAgent(
            "root-skill",
            "Slow",
            "Hangs after a partial result",
            parentAgentId: null,
            ScriptedAgent.Mode.HangWithPartial);

        await using var host = await AgctorA2AHarness.StartAsync(
            [slow],
            options => options.ActorTimeout = TimeSpan.FromMilliseconds(300));

        var response = await JsonRpc.PostAsync(host.Client, "SendMessage", JsonRpc.UserMessage("hello"));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "rpc body: {0}", body);

        var task = JsonDocument.Parse(body).RootElement.GetProperty("result").GetProperty("task");
        task.GetProperty("status").GetProperty("state").GetString().Should().Be("TASK_STATE_FAILED");
        body.Should().Contain("partial-hello");
    }

    [Fact(Timeout = 15000)]
    public async Task R5_CancelTask_RunningTask_ReturnsCanceled()
    {
        var slow = new ScriptedAgent(
            "root-skill",
            "Slow",
            "Waits until canceled",
            parentAgentId: null,
            ScriptedAgent.Mode.HangUntilCanceled);

        await using var host = await AgctorA2AHarness.StartAsync([slow]);

        var started = await JsonRpc.PostAsync(
            host.Client,
            "SendMessage",
            JsonRpc.UserMessage("hello", returnImmediately: true));
        var startedBody = await started.Content.ReadAsStringAsync();
        started.StatusCode.Should().Be(HttpStatusCode.OK, "rpc body: {0}", startedBody);
        var taskId = JsonDocument.Parse(startedBody).RootElement
            .GetProperty("result").GetProperty("task").GetProperty("id").GetString();
        var state = JsonDocument.Parse(startedBody).RootElement
            .GetProperty("result").GetProperty("task").GetProperty("status").GetProperty("state").GetString();
        state.Should().BeOneOf("TASK_STATE_SUBMITTED", "TASK_STATE_WORKING");

        var canceled = await JsonRpc.PostAsync(host.Client, "CancelTask", new { id = taskId });
        var canceledBody = await canceled.Content.ReadAsStringAsync();
        canceled.StatusCode.Should().Be(HttpStatusCode.OK, "rpc body: {0}", canceledBody);
        JsonDocument.Parse(canceledBody).RootElement
            .GetProperty("result").GetProperty("status").GetProperty("state").GetString()
            .Should().Be("TASK_STATE_CANCELED");

        var until = DateTime.UtcNow.AddSeconds(2);
        while (!slow.WasCanceled && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }

        slow.WasCanceled.Should().BeTrue();
    }

    [Fact(Timeout = 15000)]
    public async Task R6_SendStreamingMessage_EmitsStatusThenFinalArtifact()
    {
        await using var host = await AgctorA2AHarness.StartAsync([RootEcho()]);

        using var response = await JsonRpc.PostAsync(host.Client, "SendStreamingMessage", JsonRpc.UserMessage("hello"));
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "sse body: {0}", body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("text/event-stream");

        var submitted = body.IndexOf("TASK_STATE_SUBMITTED", StringComparison.Ordinal);
        var working = body.IndexOf("TASK_STATE_WORKING", StringComparison.Ordinal);
        var completed = body.IndexOf("TASK_STATE_COMPLETED", StringComparison.Ordinal);
        submitted.Should().BeGreaterThanOrEqualTo(0);
        working.Should().BeGreaterThan(submitted);
        completed.Should().BeGreaterThan(working);
        body.Should().Contain("artifact");
        body.Should().Contain("echo:hello");
    }

    [Fact(Timeout = 15000)]
    public async Task R7_TraceId_IsPropagatedOntoTheActorEnvelope()
    {
        var root = RootEcho();
        await using var host = await AgctorA2AHarness.StartAsync([root]);

        var response = await JsonRpc.PostAsync(
            host.Client,
            "SendMessage",
            JsonRpc.UserMessage("hello"),
            traceId: "trace-r7");
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "rpc body: {0}", body);
        root.LastTraceId.Should().Be("trace-r7");
    }

    [Fact(Timeout = 15000)]
    public async Task R8_Loopback_SendMessage_SucceedsWithoutAuthorization()
    {
        await using var host = await AgctorA2AHarness.StartAsync([RootEcho()]);

        using var cardRequest = new HttpRequestMessage(HttpMethod.Get, "/.well-known/agent-card.json");
        cardRequest.Headers.Authorization.Should().BeNull();
        var card = await host.Client.SendAsync(cardRequest);
        card.StatusCode.Should().Be(HttpStatusCode.OK);
        card.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);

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
        message.Headers.Authorization.Should().BeNull();
        var response = await host.Client.SendAsync(message);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, "rpc body: {0}", body);
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
        body.Should().Contain("echo:hello");
    }
}
