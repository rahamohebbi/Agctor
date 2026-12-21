using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.VideoWorkflow;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class OllamaDirectorAdvisorTests
{
    private static SceneVideoState State() => new()
    {
        ProductionEnabled = true, Model = "planner:local", Current = 1,
        Input = new("request", "story", "Cross the bridge", DirectorMode: true),
        Clips = [
            new() { Prompt = "Approach the bridge" },
            new()
            {
                Prompt = "Cross in one continuous move", DurationSeconds = 8,
                ProviderJobId = "private-job", RenderAttempt = 2, SpeechVerified = true,
                Continuity = new("concerns", "Wrong stride", ["foot sliding https://private/clip token=private"]),
                Takes = [
                    new(1, "private-first", "concerns", 60, "Missing bridge", [], [], null, null, null, null, null),
                    new(2, "private-job", "concerns", 60, "Wrong stride",
                        new() { ["motion"] = new("concerns", "Foot slips", 2) }, [], "private-media", null, null, null, null)
                ]
            }
        ]
    };

    private sealed class Client(Func<CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler, IHttpClientFactory
    {
        public string? Request { get; private set; }
        public string? Role { get; private set; }
        public int Calls { get; private set; }
        public HttpClient CreateClient(string name)
        {
            Assert.Equal("SceneVideoPlanner", name);
            return new(new SceneVideoTraceHandler("ollama") { InnerHandler = this });
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Role = SceneVideoTrace.CurrentRole;
            Request = await request.Content!.ReadAsStringAsync(ct);
            return await reply(ct);
        }
    }

    private static Task<HttpResponseMessage> Answer(string content, bool done = true) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new { done, message = new { content } }) });

    [Fact]
    public async Task Planner_recommends_one_allowed_action_from_current_evidence_without_changing_state()
    {
        var state = State();
        var before = JsonSerializer.Serialize(state);
        using var client = new Client(_ => Answer("""{"action":"motion"}"""));
        var lease = new AgentRunLease(new AgentRun { Phase = "director-advice" }, "token");
        using var scope = SceneVideoTrace.Begin(Mock.Of<IAgentRunStore>(), lease, SceneVideoRoles.Planner, NullLogger.Instance);
        var choice = await new OllamaDirectorAdvisor(client).RecommendAsync(state, ["motion", "escalate", "submit"], default);
        Assert.Equal("motion", choice);
        Assert.Equal(SceneVideoRoles.Planner, client.Role);
        Assert.Equal(SceneVideoRoles.Planner, SceneVideoTrace.CurrentRole);
        Assert.Equal(before, JsonSerializer.Serialize(state));
        using var request = JsonDocument.Parse(client.Request!);
        var body = request.RootElement;
        Assert.Equal("planner:local", body.GetProperty("model").GetString());
        var allowed = body.GetProperty("format").GetProperty("properties").GetProperty("action").GetProperty("enum");
        Assert.Equal(new[] { "motion", "escalate" }, allowed.EnumerateArray().Select(e => e.GetString()));
        var brief = body.GetProperty("messages")[1].GetProperty("content").GetString();
        Assert.Contains("Approach the bridge", brief);
        Assert.Contains("Foot slips", brief);
        Assert.Contains("Missing bridge", brief);
        Assert.Contains("SpeechVerified", brief);
        Assert.DoesNotContain("private", brief);
    }

    [Theory]
    [InlineData("""{"action":"accept"}""")]
    [InlineData("""{"action":"identity"}""")]
    [InlineData("""{"action":"motion","prompt":"modify"}""")]
    [InlineData("""{"action":"escalate","action":"motion"}""")]
    [InlineData("""{"action":"motion"}""", false)]
    [InlineData("not JSON")]
    public async Task Invalid_incomplete_or_disallowed_answer_returns_no_advice(string response, bool done = true)
    {
        using var client = new Client(_ => Answer(response, done));
        Assert.Null(await new OllamaDirectorAdvisor(client).RecommendAsync(State(), ["motion", "escalate"], default));
        Assert.Equal(1, client.Calls);
    }

    [Fact]
    public async Task Explicit_review_and_clean_take_skip_the_model()
    {
        using var client = new Client(_ => Answer("""{"action":"motion"}"""));
        var advisor = new OllamaDirectorAdvisor(client);
        var state = State();
        state.Input = state.Input with { ReviewTakes = true };
        Assert.Null(await advisor.RecommendAsync(state, ["motion"], default));
        state.Input = state.Input with { ReviewTakes = false };
        state.Clips[state.Current].VisualAccepted = true;
        Assert.Null(await advisor.RecommendAsync(state, ["motion"], default));
        Assert.Equal(0, client.Calls);
    }

    [Fact]
    public async Task Provider_failure_is_optional_but_caller_cancellation_propagates()
    {
        using var offline = new Client(_ => throw new HttpRequestException("private error"));
        Assert.Null(await new OllamaDirectorAdvisor(offline).RecommendAsync(State(), ["recheck"], default));
        using var source = new CancellationTokenSource();
        using var interrupted = new Client(ct => { source.Cancel(); throw new OperationCanceledException(ct); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new OllamaDirectorAdvisor(interrupted).RecommendAsync(State(), ["recheck"], source.Token));
    }
}
