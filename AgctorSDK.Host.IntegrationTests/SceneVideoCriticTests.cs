using System.Net;
using System.Text.Json;
using AgctorSDK.Host.Services.VideoWorkflow;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class SceneVideoCriticTests
{
    [Fact]
    public async Task Anatomy_vision_labels_the_reference_and_prior_clip_without_exposing_storage_ids()
    {
        var handler = new Handler(async request => {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var message = body.RootElement.GetProperty("messages")[1];
            Assert.Equal(new[] { "photo", "frame" }, message.GetProperty("images").EnumerateArray().Select(i => i.GetString()));
            var data = message.GetProperty("content").GetString()!;
            Assert.DoesNotContain("private-id", data);
            using var context = JsonDocument.Parse(data);
            Assert.Equal(1, context.RootElement.GetProperty("sources")[0].GetProperty("referenceFor").GetInt32());
            Assert.Equal(3, context.RootElement.GetProperty("sources")[1].GetProperty("clip").GetInt32());
            return new(HttpStatusCode.OK) { Content = JsonContent(new { findings = new[] {
                new { subject = 1, status = "clear", description = "Two wings", images = new[] { 1, 2 } }
            } }) };
        });
        var result = await new OllamaSceneVideoCritic(new Factory(handler)).InspectAnatomyAsync(
            [new("private-id", "Swallow", null)], [new("photo", "private-id", null, null), new("frame", null, "flight", 3)], default);
        Assert.Equal("Two wings", Assert.Single(result).Description);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Retake_framing_requires_an_explicit_verdict_on_the_exact_opening_frame(bool? conflict)
    {
        var handler = new Handler(async request => {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var messages = body.RootElement.GetProperty("messages");
            Assert.Equal("opening", Assert.Single(messages[1].GetProperty("images").EnumerateArray()).GetString());
            Assert.Contains("raised hand", messages[1].GetProperty("content").GetString());
            var report = new Dictionary<string, object> { ["direction"] = "Follow the raised hand." };
            if (conflict.HasValue) report["conflicts"] = conflict.Value;
            return new(HttpStatusCode.OK) { Content = JsonContent(report) };
        });
        var result = await new OllamaSceneVideoCritic(new Factory(handler)).CheckRetakeFramingAsync(
            "Keep the bird perched on the raised hand.", new(["opening", "later", "end"], [0, .5, 1]), default);
        Assert.Equal(conflict, result?.Conflicts);
    }

    [Fact]
    public async Task FilmQuality_validates_shared_review_and_separates_design_from_timed_frames()
    {
        var handler = new Handler(async request => {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var root = body.RootElement;
            Assert.Contains("anatomy", root.GetProperty("format").GetProperty("properties").GetProperty("findings").GetProperty("required").EnumerateArray().Select(a => a.GetString()));
            Assert.Contains("natural occlusion", root.GetProperty("messages")[0].GetProperty("content").GetString());
            var message = root.GetProperty("messages")[1];
            Assert.Equal(new[] {"a","b","c","design"}, message.GetProperty("images").EnumerateArray().Select(x => x.GetString()));
            Assert.Contains("outside the timeline",message.GetProperty("content").GetString());
            return new(HttpStatusCode.OK) { Content = JsonContent(new {status="passed",summary="No breaks",concerns=Array.Empty<string>(),
                findings = SceneFilmQuality.Axes.ToDictionary(axis => axis, axis => new { status="passed", note="Matches", at=(double?)null }) }) };
        });
        var result = await new OllamaSceneVideoCritic(new Factory(handler)).CheckAsync("Enter the room.",
            new(["a","b","c"],QualityEnabled:true,Designs:[new("Lead", "design")],ExpectedDesigns:1),null,default);
        Assert.Equal("passed",result.Status);
        Assert.Equal("Matches",result.Findings!["identity"].Note);
    }

    [Theory]
    [InlineData("passed", "[]", "uncertain")]
    [InlineData("passed", "[\"Unexpected sword\"]", "uncertain")]
    [InlineData("uncertain", "[]", "uncertain")]
    [InlineData("invented", "[]", "unavailable")]
    [InlineData("passed", "null", "unavailable")]
    public async Task Structured_visual_review_includes_extension_frame_and_validates_result(string status, string concerns, string expected)
    {
        var handler = new Handler(async request => {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement;
            Assert.False(body.GetProperty("stream").GetBoolean());
            var message = body.GetProperty("messages")[1];
            Assert.Equal(new[] { "previous", "start", "middle", "end" }, message.GetProperty("images").EnumerateArray().Select(x => x.GetString()));
            Assert.Contains("Story intentions", message.GetProperty("content").GetString());
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { message = new {
                content = $"{{\"status\":\"{status}\",\"summary\":\"Sampled frames reviewed\",\"concerns\":{concerns}}}" } })) };
        });
        var critic = new OllamaSceneVideoCritic(new Factory(handler));
        var result = await critic.CheckAsync("A woman on a beach", new(["start", "middle", "end"], "previous"), null, default);
        Assert.Equal(expected, result.Status);
    }
    [Fact]
    public async Task Missing_preceding_frame_cannot_pass_an_extension_review()
    {
        var critic = new OllamaSceneVideoCritic(new Factory(new Handler(_ => throw new InvalidOperationException("Should not call the model"))));
        var result = await critic.CheckAsync("Continue the story", new(["a", "b", "c"], PreviousExpected: true), null, default);
        Assert.Equal("unavailable", result.Status);
    }
    [Fact]
    public async Task Vision_outage_preserves_uncertainty_instead_of_approving()
    {
        var critic = new OllamaSceneVideoCritic(new Factory(new Handler(_ => throw new HttpRequestException("private provider details"))));
        var result = await critic.CheckAsync("Story", new(["a", "b", "c"]), null, default);
        Assert.Equal("unavailable", result.Status); Assert.DoesNotContain("private", result.Summary);
    }
    [Fact]
    public async Task Lease_cancellation_propagates_without_a_false_review_result()
    {
        using var cts = new CancellationTokenSource(); cts.Cancel();
        var critic = new OllamaSceneVideoCritic(new Factory(new Handler(_ => throw new OperationCanceledException(cts.Token))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => critic.CheckAsync("Story", new(["a", "b", "c"]), null, cts.Token));
    }
    [Theory]
    [InlineData("passed", "[]", "passed")]
    [InlineData("concerns", "[\"Repeated entrance\"]", "concerns")]
    [InlineData("concerns", "[\"Unexplained reversal\"]", "concerns")]
    [InlineData("uncertain", "[]", "uncertain")]
    [InlineData("not_applicable", "[]", "uncertain")]
    public async Task Ordered_boundaries_check_action_progression_even_when_appearance_matches(string transition, string concerns, string expected)
    {
        var handler = new Handler(async request => {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement;
            var messages = body.GetProperty("messages");
            Assert.Contains("repeated entrances", messages[0].GetProperty("content").GetString());
            Assert.Contains("Distinguish camera changes", messages[0].GetProperty("content").GetString());
            Assert.Equal(new[] { "p1", "p2", "p3", "o1", "o2", "o3", "middle", "e1", "e2", "e3" },
                messages[1].GetProperty("images").EnumerateArray().Select(x => x.GetString()));
            var ending = new { status = "observed", position = "Inside", motion = "Toward bench", heldObjects = "Pot", completedActions = "Entrance complete", camera = "Behind" };
            return new(HttpStatusCode.OK) { Content = JsonContent(new { status = "passed", summary = "Sampled movement reviewed", concerns = JsonSerializer.Deserialize<string[]>(concerns), transitionStatus = transition, ending }) };
        });
        var current = new SceneVideoEvidence(["start", "middle", "end"], PreviousExpected: true,
            Opening: new(["o1", "o2", "o3"], [0, .75, 1.5]), Ending: new(["e1", "e2", "e3"], [13.5, 14.25, 14.95]),
            PreviousEnding: new(["p1", "p2", "p3"], [13.5, 14.25, 14.95]));
        var result = await new OllamaSceneVideoCritic(new Factory(handler)).CheckAsync("Continue watering", current, null, default);
        Assert.Equal(expected, result.Status); Assert.Equal("Entrance complete", result.Ending!.CompletedActions);
        Assert.False(string.IsNullOrWhiteSpace(result.Model));
    }
    [Fact]
    public async Task Invalid_sample_timing_cannot_claim_a_verified_transition()
    {
        var handler = new Handler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
            Content = JsonContent(new { status = "passed", summary = "Looks consistent", concerns = Array.Empty<string>(), transitionStatus = "passed" }) }));
        var result = await new OllamaSceneVideoCritic(new Factory(handler)).CheckAsync("Continue", new(["a", "b", "c"], "prior", true,
            Opening: new(["a", "b", "c"], [0, 0, 1]), Ending: new(["a", "b", "c"], [2, 3, 4])), null, default);
        Assert.Equal("uncertain", result.Status); Assert.Null(result.Ending);
    }

    [Fact]
    public async Task Abrupt_camera_direction_reversal_across_cut_flags_concern_even_if_model_returns_passed()
    {
        var handler = new Handler(_ => {
            var ending = new {
                status = "observed", position = "Balcony", motion = "Tilting down", heldObjects = "None",
                completedActions = "Shot ended", camera = "Wide",
                cameraTrack = new { movement = "tilt-down", direction = "downward", speed = "slow", framing = "wide", transitionGuidance = "Hold steady" }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                Content = JsonContent(new { status = "passed", summary = "Looks okay", concerns = Array.Empty<string>(), transitionStatus = "passed", ending })
            });
        });
        var current = new SceneVideoEvidence(
            ["start", "middle", "end"],
            PreviousExpected: true,
            Opening: new(["o1", "o2", "o3"], [0, .75, 1.5]),
            Ending: new(["e1", "e2", "e3"], [13.5, 14.25, 14.95]),
            PreviousEnding: new(["p1", "p2", "p3"], [13.5, 14.25, 14.95]),
            OpeningCamera: new("tilt-down", 0.0, 0.14, 0.0, "moderate", 0.92, true),
            EndingCamera: new("tilt-down", 0.0, 0.10, 0.0, "slow", 0.90, true),
            PreviousEndingCamera: new("tilt-up", 0.0, -0.12, 0.0, "slow", 0.95, true));
        var result = await new OllamaSceneVideoCritic(new Factory(handler)).CheckAsync("Continue upward toward moon", current, null, default);
        Assert.Equal("concerns", result.Status);
        Assert.Equal("concerns", result.TransitionStatus);
        Assert.Contains(result.Concerns, c => c.Contains("Camera movement reversed", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("tilt-down", result.Ending!.CameraTrack!.Movement);
    }

    [Fact]
    public async Task Outgoing_anchor_review_sends_following_opening_frames_and_flags_outgoing_camera_reversal()
    {
        var handler = new Handler(async request => {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement;
            var message = body.GetProperty("messages")[1];
            Assert.Equal(new[] { "o1", "o2", "o3", "middle", "e1", "e2", "e3", "n1", "n2", "n3" },
                message.GetProperty("images").EnumerateArray().Select(x => x.GetString()));
            Assert.Contains("Following kept clip expected: True", message.GetProperty("content").GetString());
            var ending = new {
                status = "observed", position = "Pier edge", motion = "Arriving at pier", heldObjects = "Compass",
                completedActions = "Approached pier", camera = "Medium",
                cameraTrack = new { movement = "pan-left", direction = "left", speed = "slow", framing = "medium", transitionGuidance = "Settle" }
            };
            return new HttpResponseMessage(HttpStatusCode.OK) {
                Content = JsonContent(new { status = "passed", summary = "Sampled clip reviewed", concerns = Array.Empty<string>(), transitionStatus = "passed", ending })
            };
        });
        var current = new SceneVideoEvidence(
            ["start", "middle", "end"],
            PreviousExpected: false,
            Opening: new(["o1", "o2", "o3"], [0, .5, 1.0]),
            Ending: new(["e1", "e2", "e3"], [3.5, 4.25, 4.95]),
            EndingCamera: new("pan-left", -0.10, 0.0, 0.0, "slow", 0.92, true),
            NextExpected: true,
            NextOpening: new(["n1", "n2", "n3"], [0, .5, 1.0]),
            NextOpeningCamera: new("pan-right", 0.11, 0.0, 0.0, "slow", 0.91, true));
        var result = await new OllamaSceneVideoCritic(new Factory(handler)).CheckAsync("Replace clip 1 into clip 2", current, null, default);
        Assert.Equal("concerns", result.Status);
        Assert.Equal("concerns", result.TransitionStatus);
        Assert.Contains(result.Concerns, c => c.Contains("following clip", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(1, 10, 10)]
    [InlineData(45, 45, 45)]
    [InlineData(180, 180, 90)]
    [InlineData(300, 300, 90)]
    [InlineData(900, 300, 90)]
    public void Vision_budget_allows_slow_models_and_bounds_the_ending_check(int configured, int seconds, int endingSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), OllamaSceneVideoCritic.ReviewTimeout(configured));
        Assert.Equal(TimeSpan.FromSeconds(endingSeconds), OllamaSceneVideoCritic.ReviewTimeout(configured, endingOnly: true));
    }

    [Theory]
    [InlineData("right", "passed", "passed")]
    [InlineData("left", "passed", "concerns")]
    [InlineData("absent", "passed", "concerns")]
    [InlineData("uncertain", "passed", "uncertain")]
    [InlineData("right", "concerns", "concerns")]
    [InlineData(null, "passed", "uncertain")]
    public async Task Hand_review_checks_anatomical_side_even_when_general_review_passes(string? observed, string motion, string expected)
    {
        var handler = new Handler(async request => {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var schema = body.RootElement.GetProperty("format").GetProperty("properties").GetProperty("handCheck").GetProperty("properties");
            Assert.Equal(2, schema.GetProperty("opening").GetProperty("minItems").GetInt32());
            Assert.Equal(0, schema.GetProperty("ending").GetProperty("maxItems").GetInt32());
            var labels = body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            Assert.Contains("Finch", labels);
            Assert.DoesNotContain("\"Side\"", labels);
            return new(HttpStatusCode.OK) { Content = JsonContent(new {
                status = "passed", summary = "Stable", concerns = Array.Empty<string>(),
                handCheck = observed == null ? null : new SceneHandObservation([observed, "right"], [], motion, "Inspect wrist at 0.2s")
            }) };
        });
        var result = await new OllamaSceneVideoCritic(new Factory(handler)).CheckAsync("Both fly away.",
            new(["first", "middle", "last"], HandContacts: new([new("Finch", "Mira", "right"), new("Robin", "Mira", "right")], [])),
            null, default);
        Assert.Equal(expected, result.Status);
        if (observed == "left") Assert.Contains("Finch should be on Mira's right hand", Assert.Single(result.Concerns));
    }

    private static SceneVideoEvidence EndingSamples() => new(["start", "middle", "end"],
        PreviousExpected: true, NextExpected: true, QualityEnabled: true, Designs: [new("Lead", "reference")],
        Ending: new(["e1", "e2", "e3"], [8.5, 9.25, 9.75]), DurationSeconds: 10,
        EndingCamera: new("pan-left", -.12, 0, 0, "slow", .91, true));

    [Theory]
    [InlineData("observed", "passed")]
    [InlineData("uncertain", "uncertain")]
    public async Task Ending_check_only_reviews_three_saved_frames_and_never_certifies_a_cut(string status, string expected)
    {
        string? model = null;
        var handler = new Handler(async request => {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var root = body.RootElement;
            model = root.GetProperty("model").GetString();
            var messages = root.GetProperty("messages");
            Assert.Contains("ENDING", messages[0].GetProperty("content").GetString());
            var user = messages[1];
            Assert.Equal(new[] { "e1", "e2", "e3" }, user.GetProperty("images").EnumerateArray().Select(x => x.GetString()));
            var context = user.GetProperty("content").GetString()!;
            Assert.Contains("[8.5,9.25,9.75]", context);
            Assert.Contains("pan-left", context);
            Assert.DoesNotContain("omitted", context);
            Assert.False(root.GetProperty("format").GetProperty("properties").TryGetProperty("findings", out _));
            return new(HttpStatusCode.OK) { Content = JsonContent(new {
                status, position = "At counter", motion = "Setting down bread", heldObjects = "Loaf",
                completedActions = "Entered kitchen", camera = "Wide",
                cameraTrack = new { movement = "pan", direction = "left", speed = "slow", framing = "wide", transitionGuidance = "Continue left" }
            }) };
        });
        var result = await new OllamaSceneVideoCritic(new Factory(handler))
            .InspectEndingAsync(new string('x', 2000) + "omitted", EndingSamples(), default);
        Assert.Equal(expected, result.Status);
        Assert.Equal(status, result.Ending!.Status);
        Assert.Equal("Entered kitchen", result.Ending.CompletedActions);
        Assert.False(string.IsNullOrWhiteSpace(model));
        Assert.Equal(model, result.Model);
        Assert.Null(result.TransitionStatus);
        Assert.Null(result.Findings);
    }

    [Fact]
    public async Task Ending_check_rejects_unusable_or_conflicting_evidence_before_inference()
    {
        var critic = new OllamaSceneVideoCritic(new Factory(new Handler(_ => throw new Exception("Unexpected model call"))));
        var samples = EndingSamples();
        foreach (var evidence in new[] {
            samples with { Ending = null },
            samples with { Ending = new(["a", "b", "c"], [8, 9, 9]) },
            samples with { DurationSeconds = 9 },
            samples with { EndingMotion = new(.4, "mixed", false) }
        })
        {
            var result = await critic.InspectEndingAsync("Scene", evidence, default);
            Assert.Equal("uncertain", result.Status);
            Assert.Null(result.Ending);
        }
    }

    [Fact]
    public async Task Ending_check_preserves_uncertainty_on_malformed_results_and_timeouts_and_propagates_cancellation()
    {
        var critic = new OllamaSceneVideoCritic(new Factory(new Handler(_ =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(new { status = "observed" }) }))));
        var result = await critic.InspectEndingAsync("Scene", EndingSamples(), default);
        Assert.Equal("uncertain", result.Status);
        Assert.Null(result.Ending);
        var slow = new OllamaSceneVideoCritic(new Factory(new Handler(_ => throw new OperationCanceledException("provider details"))));
        result = await slow.InspectEndingAsync("Scene", EndingSamples(), default);
        Assert.Equal("uncertain", result.Status);
        Assert.Contains("timed out", result.Summary);
        Assert.DoesNotContain("provider details", result.Summary);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.InspectEndingAsync("Scene", EndingSamples(), new CancellationToken(true)));
    }

    [Fact]
    public async Task Inspect_opening_returns_observed_opening_state_for_anchor_clip()
    {
        var handler = new Handler(async request => {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement;
            var message = body.GetProperty("messages")[1];
            Assert.Equal(new[] { "n1", "n2", "n3" },
                message.GetProperty("images").EnumerateArray().Select(x => x.GetString()));
            var opening = new {
                status = "observed", position = "Baker at counter", motion = "Lifting knife", heldObjects = "Bread knife",
                completedActions = "Loaf on board", camera = "Medium close-up",
                cameraTrack = new { movement = "static", direction = "none", speed = "still", framing = "medium close-up", transitionGuidance = "Settle camera cleanly on counter" }
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent(opening) };
        });
        var state = await new OllamaSceneVideoCritic(new Factory(handler)).InspectOpeningAsync(
            "Baker slices bread",
            new(["n1", "n2", "n3"], [0.0, 0.5, 1.0]),
            new("static", 0.0, 0.0, 0.0, "still", 1.0, true),
            default);
        Assert.NotNull(state);
        Assert.Equal("observed", state!.Status);
        Assert.Equal("Baker at counter", state.Position);
        Assert.Equal("Settle camera cleanly on counter", state.CameraTrack!.TransitionGuidance);
    }
    [Fact]
    public async Task Action_review_preserves_both_cuts_and_flags_a_collision_even_if_the_cuts_match()
    {
        var handler = new Handler(async request => {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement;
            var messages = body.GetProperty("messages");
            Assert.Contains("physical intersections", messages[0].GetProperty("content").GetString());
            Assert.Contains("Normal occlusion", messages[0].GetProperty("content").GetString());
            Assert.Contains("ACTION samples at seconds [2.2,5,7.8]", messages[1].GetProperty("content").GetString());
            Assert.Equal(new[] { "p1","p3","o1","o3","a1","a2","a3","e1","e3","n1","n3" },
                messages[1].GetProperty("images").EnumerateArray().Select(x => x.GetString()));
            var ending = new { status = "observed", position = "Behind", motion = "Still", heldObjects = "None", completedActions = "Seated", camera = "Wide" };
            return new(HttpStatusCode.OK) { Content = JsonContent(new { status = "passed", summary = "Cuts match",
                concerns = new[] { "Body crosses solid counter at 2.2s" }, transitionStatus = "passed", ending }) };
        });
        var evidence = new SceneVideoEvidence(["start","middle","end"], PreviousExpected: true,
            Opening: new(["o1","o2","o3"], [0,.75,1.5]), Ending: new(["e1","e2","e3"], [8.5,9,9.75]),
            PreviousEnding: new(["p1","p2","p3"], [8.5,9,9.75]), NextExpected: true,
            NextOpening: new(["n1","n2","n3"], [0,.75,1.5]), Interior: new(["a1","a2","a3"], [2.2,5,7.8]));
        var result = await new OllamaSceneVideoCritic(new Factory(handler)).CheckAsync("Walk around the counter", evidence, null, default);
        Assert.Equal("concerns", result.Status);
        Assert.Equal("passed", result.TransitionStatus);
    }

    private static StringContent JsonContent(object report) => new(JsonSerializer.Serialize(new { message = new { content = JsonSerializer.Serialize(report) } }));
    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory { public HttpClient CreateClient(string name) => new(handler, false); }
    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
