using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Models.SceneMemory;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.VideoWorkflow;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class SceneStarterReferencesTests
{
    [Fact]
    public async Task Starter_references_seed_memory_reach_planner_and_isolate_shots_by_participation()
    {
        await using var factory = new Factory();
        using var http = factory.CreateClient();
        var request = new
        {
            requestId = Guid.NewGuid().ToString(),
            prompt = "Create a promo following the warm loaf from oven to doorstep.",
            totalSeconds = 30,
            clipSeconds = 15,
            reviewPlan = true,
            references = new object[]
            {
                new { name = "Baker", kind = "Character", referenceImageIds = new[] { "img-baker.png" }, description = "Flour-dusted apron" },
                new { name = "Buyer", kind = "Character", referenceImageIds = new[] { "img-buyer.png" } },
                new { name = "Sourdough", kind = "Thing", referenceImageIds = new[] { "img-loaf.png" } },
                new { name = "Bakery Kitchen", kind = "Location", referenceImageIds = new[] { "img-kitchen.png" } },
            }
        };

        var response = await http.PostAsJsonAsync("/api/scenarios/scene-video-chain/runs", request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var run = (await response.Content.ReadFromJsonAsync<AgentRun>())!;

        for (var i = 0; i < 10 && run.Status != "waiting"; i++)
        {
            await factory.Tick();
            run = (await http.GetFromJsonAsync<AgentRun>(response.Headers.Location))!;
        }

        Assert.Equal("waiting", run.Status);
        Assert.Equal("review", run.Question!.Kind);

        // Planner saw ALL starter references even though the high-level prompt didn't spell their tag names verbatim.
        Assert.Equal(new[] { "Baker", "Bakery Kitchen", "Buyer", "Sourdough" },
            factory.PlannerSpy.PlannedEntityNames.OrderBy(n => n).ToArray());

        // Seeded workspace persists Character, Object (normalized from "Thing"), and Location with reference image defaults.
        var memory = factory.Services.GetRequiredService<ISceneMemoryStore>();
        var workspace = await memory.GetAsync(run.WorkspaceId);
        Assert.Equal("Object", workspace.Entities.Single(e => e.Name == "Sourdough").Kind);
        Assert.Equal("img-baker.png", workspace.Entities.Single(e => e.Name == "Baker").Studio!.Defaults["cynelo_reference_image_1"]);

        // Per-clip plan-review details only connect each clip's actual participants:
        // Clip 1: Baker + Sourdough + Bakery Kitchen (NO Buyer). Clip 2: Buyer + Sourdough (NO Baker / Bakery Kitchen).
        var state = SceneVideoLoop.State(run);
        Assert.Equal(2, state.Clips.Count);
        var clip1Refs = state.Clips[0].PlanDetails!.References.Select(r => r.Name).OrderBy(n => n).ToArray();
        var clip2Refs = state.Clips[1].PlanDetails!.References.Select(r => r.Name).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "Baker", "Bakery Kitchen", "Sourdough" }, clip1Refs);
        Assert.Equal(new[] { "Buyer", "Sourdough" }, clip2Refs);
        Assert.Equal(["img-loaf.png"], state.Clips[1].PlanDetails!.References.Single(r => r.Name == "Sourdough").ImageIds);
    }

    [Fact]
    public async Task Starter_references_reject_duplicate_tags_and_invalid_kinds()
    {
        await using var factory = new Factory();
        using var http = factory.CreateClient();
        var duplicate = await http.PostAsJsonAsync("/api/scenarios/scene-video-chain/runs", new
        {
            requestId = Guid.NewGuid().ToString(),
            prompt = "A bakery story.",
            references = new[]
            {
                new { name = "Baker", kind = "Character", referenceImageIds = new[] { "a.png" } },
                new { name = "baker", kind = "Object", referenceImageIds = new[] { "b.png" } },
            }
        });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);

        var invalidKind = await http.PostAsJsonAsync("/api/scenarios/scene-video-chain/runs", new
        {
            requestId = Guid.NewGuid().ToString(),
            prompt = "A bakery story.",
            references = new[]
            {
                new { name = "Baker", kind = "Soundtrack", referenceImageIds = new[] { "a.png" } },
            }
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidKind.StatusCode);
    }

    private sealed class Stories(ISceneMemoryStore memory) : ISceneVideoStoryGateway
    {
        public async Task<SceneVideoStory> EnsureAsync(string key, string name, CancellationToken ct)
        {
            var workspace = await memory.ConnectAsync(name, new("cynelo", "test-owner", "sequence-" + key), cancellationToken: ct);
            return new(workspace.Id, workspace.Connection!.StoryId, workspace.Name);
        }
        public async Task<IReadOnlyList<SceneVideoStory>> ListAsync(CancellationToken ct) =>
            (await memory.ListAsync(ct)).Where(w => w.Connection != null).Select(w => new SceneVideoStory(w.Id, w.Connection!.StoryId, w.Name)).ToArray();
    }

    private sealed class Factory : AgctorWebApplicationFactory
    {
        private readonly string dir = Path.Combine(Path.GetTempPath(), "agctor-starter-refs-" + Guid.NewGuid().ToString("N"));
        public Planner PlannerSpy { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:SceneVideo:WorkerEnabled"] = "false",
                ["Agctor:SceneVideo:StorePath"] = Path.Combine(dir, "runs.db"),
                ["Agctor:SceneMemory:StorePath"] = Path.Combine(dir, "scene.db"),
            }));
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ISceneMemoryStore>(new SqliteSceneMemoryStore(Path.Combine(dir, "isolated-scene.db")));
                services.AddSingleton<IAgentRunStore>(new SqliteAgentRunStore(Path.Combine(dir, "isolated-runs.db")));
                services.AddSingleton<ISceneVideoPlanner>(PlannerSpy);
                services.AddSingleton<IScenePromptInterpreter, Interpreter>();
                services.AddSingleton<ISceneVideoRenderer, Renderer>();
                services.AddSingleton<ISceneVideoStoryGateway, Stories>();
                services.AddSingleton<ISceneVideoProduction, Production>();
                services.AddSingleton<ISceneVideoCritic, Critic>();
                services.AddSingleton<ISceneAudioEngineer, Audio>();
            });
        }

        public async Task Tick()
        {
            var store = Services.GetRequiredService<IAgentRunStore>();
            var lease = await store.ClaimAsync(TimeSpan.FromMinutes(1));
            if (lease != null) await Services.GetRequiredService<SceneVideoLoop>().StepAsync(lease, default);
        }
    }

    private sealed class Planner : ISceneVideoPlanner
    {
        public string[] PlannedEntityNames { get; private set; } = [];

        public Task<SceneVideoPlan> PlanAsync(SceneWorkspace w, SceneVideoState s, IReadOnlyList<int> durations, CancellationToken ct)
        {
            PlannedEntityNames = w.Entities.Select(e => e.Name).ToArray();
            return Task.FromResult(new SceneVideoPlan(
            [
                "Inside Bakery Kitchen, Baker pulls the warm Sourdough loaf from the stone oven.",
                "At a sunny wooden doorway, Buyer receives the Sourdough loaf with a smile."
            ]));
        }
    }

    private sealed class Interpreter : IScenePromptInterpreter
    {
        public Task<ScenePromptExtraction> InterpretAsync(SceneWorkspace w, string p, string m, CancellationToken ct) =>
            Task.FromResult(new ScenePromptExtraction([], [], []));
    }

    private sealed class Renderer : ISceneVideoRenderer
    {
        public bool IsConfigured => true;
        public Task<SceneRenderJob> EnsureAsync(string key, SceneRenderRequest request, CancellationToken ct) =>
            Task.FromResult(new SceneRenderJob(key, "completed", "https://example.test/video.mp4", "https://example.test/frame.jpg"));
        public Task<SceneRenderJob> GetAsync(string key, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class Production : ISceneVideoProduction
    {
        public Task<SceneVideoProject> EnsureProjectAsync(string run, string story, string mode, string name, CancellationToken ct,
            string? projectId = null, int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) =>
            Task.FromResult(new SceneVideoProject(projectId ?? "project"));
        public Task<SceneVideoEvidence> EvidenceAsync(string key, CancellationToken ct) =>
            Task.FromResult(new SceneVideoEvidence(["a", "b"], Opening: new(["a", "b"], [0, .5]), Ending: new(["a", "b"], [9, 9.8])));
        public Task<SceneAudioDraft> PrepareClipAudioAsync(string run, string project, IReadOnlyList<string> keys, SceneAudioPlan plan, CancellationToken ct,
            int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) =>
            Task.FromResult(new SceneAudioDraft(true, "Ok", JsonSerializer.SerializeToElement(new { })));
        public Task<SceneAudioDraft> PrepareAudioAsync(string run, string project, IReadOnlyList<string> keys, SceneAudioPlan plan, CancellationToken ct,
            int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) =>
            Task.FromResult(new SceneAudioDraft(true, "Ok", JsonSerializer.SerializeToElement(new { })));
        public Task<SceneVideoDelivery> FinishAudioAsync(string run, string project, IReadOnlyList<string> keys, string choice, CancellationToken ct,
            int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) =>
            Task.FromResult(new SceneVideoDelivery("https://example.test/finished.mp4"));
        public Task<SceneVideoDelivery> FinishAsync(string run, string project, IReadOnlyList<string> keys, CancellationToken ct,
            int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) =>
            Task.FromResult(new SceneVideoDelivery("https://example.test/finished.mp4"));
    }

    private sealed class Audio : ISceneAudioEngineer
    {
        public Task<SceneAudioPlan> PlanAsync(string prompt, string model, CancellationToken ct) => Task.FromResult(new SceneAudioPlan(false, "Balance"));
        public Task<SceneContinuityReport> ReviewAsync(string prompt, string model, SceneAudioDraft draft, CancellationToken ct) => Task.FromResult(new SceneContinuityReport("passed", "Ok", []));
    }

    private sealed class Critic : ISceneVideoCritic
    {
        public Task<SceneContinuityReport> CheckAsync(string prompt, SceneVideoEvidence current, SceneVideoEvidence? previous, CancellationToken ct) =>
            Task.FromResult(new SceneContinuityReport("passed", "Ok", [], new("observed", "Kitchen", "Standing", "Loaf", "Steady", "Wide"), "not_applicable", "fake"));
    }
}
