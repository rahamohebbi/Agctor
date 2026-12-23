using AgctorSDK.Host.Services.VideoWorkflow;
using AgctorSDK.Core.Workflows;
using System.Text.Json;
using Xunit;
namespace AgctorSDK.Host.IntegrationTests;

public class SceneFilmQualityTests
{
    static SceneVideoClip Clip() => new() {
        ProviderJobId = "id", DurationSeconds = 10, Continuity = new("passed", "Clear", [], Findings:
            SceneFilmQuality.Axes.ToDictionary(a => a, a => new FilmFinding("passed", "Clear")))
    };
    [Theory]
    [InlineData("sound-design", SceneVideoRoles.Sound)]
    [InlineData("dialogue-sync", SceneVideoRoles.Sync)]
    [InlineData("design-plan", SceneVideoRoles.Design)]
    [InlineData("color-check", SceneVideoRoles.Color)]
    [InlineData("audience-check", SceneVideoRoles.Audience)]
    [InlineData("edit-check", SceneVideoRoles.Editor)]
    [InlineData("motion-plan", SceneVideoRoles.Motion)]
    [InlineData("identity-plan", SceneVideoRoles.Identity)]
    [InlineData("camera-plan", SceneVideoRoles.Photography)]
    [InlineData("performance-plan", SceneVideoRoles.Performance)]
    [InlineData("take-select", SceneVideoRoles.Selection)]
    public void Specialists_have_mailboxes_without_render_access(string phase, string role)
    {
        Assert.Equal(role, SceneVideoRoles.Owner(new AgentRun { Phase = phase }));
        Assert.Contains(role, SceneVideoRoles.Agents);
        Assert.False(SceneVideoRoles.MayInvoke(role, "Video rendering"));
    }

    [Fact]
    public void Sync_requires_independent_words_and_visible_speech_and_foley_needs_action_evidence()
    {
        var clip = Clip();
        clip.VisualCues = new([new(4, 5, "lip-sync", "Lead", "speaks"), new(6, 6.5, "action-hit", "Door", "Latch clicks")], "Observed");
        Assert.Contains("Latch clicks", SceneFilmQuality.SoundDirection(clip));
        Assert.Null(SceneFilmQuality.SyncConcern(clip));
        clip.SpeechVerified = true;
        clip.Speech = new("detected","en",1,"Hello","Verified",Words:[new("Hello",0,1)]);
        Assert.NotNull(SceneFilmQuality.SyncConcern(clip));
        clip.Speech = clip.Speech with { Words=[new("Hello",3.9,4.3)] };
        Assert.Null(SceneFilmQuality.SyncConcern(clip));
    }

    [Fact]
    public void Missing_or_invalid_evidence_never_passes()
    {
        var clip = Clip();
        SceneFilmQuality.Assess(clip, null);
        Assert.False(clip.VisualAccepted);
        Assert.Null(clip.RecommendedAttempt);
        clip.Continuity = Clip().Continuity;
        clip.Continuity!.Findings!["motion"] = new("passed","OK", 44);
        SceneFilmQuality.Assess(clip, new(240,10,[]));
        Assert.Single(clip.Takes);
        Assert.Equal("uncertain", clip.Takes[0].Findings["motion"].Status);
        Assert.Null(clip.RecommendedAttempt);
    }

    [Fact]
    public void Defects_cannot_be_averaged_away_and_rechecking_replaces_the_same_attempt()
    {
        var clip = Clip();
        SceneFilmQuality.Assess(clip, new(240,10,[]));
        Assert.True(clip.VisualAccepted);
        clip.RenderAttempt++;
        clip.Continuity = Clip().Continuity;
        clip.Continuity!.Findings!["motion"] = new("concerns", "Crosses table. Walk around the near edge.", 3.5);
        SceneFilmQuality.Assess(clip, new(240,10,[]));
        Assert.Equal(1, clip.RecommendedAttempt);
        Assert.False(clip.VisualAccepted);
        Assert.Contains("3.5s", clip.Continuity.Concerns.Single());
        clip.Continuity = Clip().Continuity;
        SceneFilmQuality.Assess(clip, new(240,10,[new("flash", 2.1,2.2)]));
        Assert.Equal(2, clip.Takes.Count);
        Assert.False(clip.VisualAccepted);
        Assert.Equal("uncertain",clip.Takes.Last().Status);
    }

    [Fact]
    public void Crew_schema_is_optional_and_preserves_legacy_report()
    {
        var old = new {required=new[]{"status"}, properties=new { status = new {type="string"} } };
        Assert.Same(old, SceneFilmQuality.Schema(old,false));
        var schema = JsonSerializer.SerializeToElement(SceneFilmQuality.Schema(old,true));
        Assert.Equal(9, schema.GetProperty("properties").GetProperty("findings").GetProperty("required").GetArrayLength());
    }

    [Theory]
    [InlineData("concerns", false)]
    [InlineData("uncertain", false)]
    [InlineData("na", true)]
    public void Anatomy_affects_take_selection_without_penalizing_empty_scenes(string status, bool expected)
    {
        var clip = Clip();
        clip.Continuity!.Findings!["anatomy"] = new(status, "Inspect the left wrist.", 5.25);
        SceneFilmQuality.Assess(clip, new(240, 10, []));
        Assert.Equal(expected, clip.VisualAccepted);
        Assert.Equal(expected, clip.RecommendedAttempt.HasValue);
        if (status == "concerns") Assert.Contains("anatomy at 5.25s", clip.Continuity.Concerns.Single());
    }
}
