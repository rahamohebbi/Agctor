using System.Text.Json;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.VideoWorkflow;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

public sealed partial class SceneVideoWorkflowTests
{
    [Fact]
    public void Anatomy_needs_a_matching_reference_or_distinct_consistent_views_of_the_same_character()
    {
        SceneAnatomySubject[] cast = [new("a", "Cyno", null), new("b", "Swallow", null)];
        SceneAnatomyImage[] images = [new("photo", "a", null, null), new("side", null, "previous", 3),
            new("wide", null, "previous", 3), new("wide", null, "previous", 3)];
        var prior = new Dictionary<string, string[]> { ["previous"] = ["a"] };
        SceneAnatomyObservation[] Check(params SceneAnatomyFinding[] findings) =>
            SceneVideoLoop.SupportedAnatomy(cast, images, prior, findings);
        var good = new SceneAnatomyFinding(1, "clear", "Two articulated arms", [1]);
        Assert.Equal("reference image", Assert.Single(Check(good)).Source);
        Assert.Equal("clip 3", Assert.Single(Check(good with { Images = [2, 3] })).Source);
        Assert.Empty(Check(good with { Subject = 2 }));
        Assert.Empty(Check(good with { Subject = 2, Images = [2, 3] }));
        Assert.Empty(Check(good with { Images = [2] }));
        Assert.Empty(Check(good with { Images = [3, 4] }));
        Assert.Empty(Check(good with { Images = [0] }));
        Assert.Empty(Check(good with { Status = "uncertain" }));
        Assert.Empty(Check(good, good with { Description = "One arm" }));
        Assert.Empty(Check(good with { Description = "<d>Speech</d>" }));
        Assert.Empty(Check(good with { Description = "Robot with a spherical helmet, visible white articulated arm and hand, dark scarf.", Images = [2, 3] }));
        Assert.Empty(Check(good with { Description = "Only one hand visible.", Images = [2, 3] }));
        Assert.Single(Check(good with { Description = "Two visible white articulated arms and two hands.", Images = [2, 3] }));
        Assert.Single(Check(good with { Description = "Single articulated arm.", Images = [1] }));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Anatomy_is_saved_before_the_first_render_and_survives_a_restart(bool interrupted, bool clipsOnly)
    {
        var run = await Create(seconds: 10);
        var w = await memory.ConnectAsync("Cyno", new("studio", "p", "story"), run.WorkspaceId);
        w = clipsOnly ? await memory.AddEntityAsync(w.Id, "Cyno", "Character")
            : await memory.SyncStudioAsync(w.Id, "hero", new("robot", 1, "Cyno", "Character"));
        var id = w.Entities.Single().Id;
        const string body = "Two arms, each with one mechanical hand";
        const string action = "Cyno watches the bird.";
        foreach (var shot in new[] { "before", "current" })
            w = await memory.ApplyPromptAsync(w.Id, new(shot, ScenePromptReducer.Revision(w), action,
                "Bird", "test", new([], [], [])));
        var lease = (await runs.ClaimAsync(TimeSpan.FromMinutes(1)))!;
        var state = SceneVideoLoop.State(lease.Run);
        state.ProductionEnabled = true;
        state.WorkspaceRevision = ScenePromptReducer.Revision(w);
        state.StoryId = "story";
        state.ProjectId = "project";
        state.Input = state.Input with { StoryMode = "continue", ReplaceClipIndex = 2 };
        state.Clips = [new() { ShotId = "current", Prompt = action, DurationSeconds = 10,
            VideoPrompt = SceneVideoPromptBuilder.Prepare(w, "current", state.WorkspaceRevision).Prompt }];
        lease.Run.Phase = "submit";
        lease.Run.State = JsonSerializer.SerializeToElement(state);
        await runs.SaveAsync(lease, "test", "ready", "Ready");
        var calls = 0;
        production.Anatomy = request => {
            calls++;
            return [clipsOnly ? new("private-side", null, "before", 1) : new("private-photo", id, null, null),
                new("private-frame", null, "before", 1)];
        };
        critic.Anatomy = [new(1, "clear", body, [1, 2])];
        run = await ActorTick(run.Id);
        var pending = SceneVideoLoop.State(run).Clips.Single().PendingAnatomy;
        Assert.NotNull(pending);
        Assert.DoesNotContain("private-photo", run.State.GetRawText());
        Assert.DoesNotContain("private-frame", run.State.GetRawText());
        Assert.Empty(renderer.Requests);
        if (interrupted) await memory.LearnAnatomyAsync(w.Id, state.WorkspaceRevision, pending);
        run = await ActorTick(run.Id);
        var saved = await memory.GetAsync(w.Id);
        Assert.Equal(body, saved.Entities.Single().Anatomy);
        Assert.Equal(clipsOnly ? "clip 1" : "reference image, clip 1", saved.Entities.Single().AnatomySource);
        Assert.Contains(SceneVideoLoop.State(run).DirectorDecisions, d => d.Phase == "anatomy");
        await ActorTick(run.Id);
        var request = Assert.Single(renderer.Requests);
        Assert.Contains(body, request.Prompt);
        Assert.Contains(action, request.Prompt);
        Assert.Equal(ScenePromptReducer.Revision(saved), request.ExpectedRevision);
        Assert.Equal(1, calls);
        saved = await memory.SyncStudioAsync(w.Id, "hero", new("robot", 2, "Cyno", "Character", EntityId: id));
        Assert.Null(saved.Entities.Single().Anatomy);
        saved = await memory.SaveCharacterAnatomyAsync(w.Id, id, ScenePromptReducer.Revision(saved), "One prosthetic arm");
        saved = await memory.LearnAnatomyAsync(w.Id, ScenePromptReducer.Revision(saved), pending);
        Assert.Equal("One prosthetic arm", saved.Entities.Single().Anatomy);
        Assert.Null(saved.Entities.Single().AnatomySource);
    }
}
