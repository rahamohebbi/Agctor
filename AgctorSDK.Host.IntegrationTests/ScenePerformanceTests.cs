using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Host.Services.VideoWorkflow;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class ScenePerformanceTests
{
    private static ScenePromptRecord Shot(string text) => new("a", text, "First", "test", 1, 2, DateTimeOffset.UtcNow);

    [Fact]
    public void Character_and_scene_emotions_are_independent_and_never_look_ahead()
    {
        var t = DateTimeOffset.UtcNow;
        var w = new SceneWorkspace("w", "Film", t, [new("m","Maya","Character"), new("r","Studio","Location")],
            [new(1,"m","emotion","calm","",t), new(2,"r","scene_emotion","tense","",t),
             new(3,"m","expression","quiet resolve","",t), new(4,"m","delivery","softly","",t)]);
        var first = ScenePerformance.At(w, Shot("Maya speaks."));
        var second = ScenePerformance.At(w, Shot("Mood: heroic.") with { FirstSequence=3, LastSequence=4 });
        var a = first.Transition("Maya", "coral", null, null);
        var b = second.Transition("Maya", "coral", "a", a);
        Assert.Equal("calm", a.Emotion);
        Assert.Equal("tense", a.SceneEmotion);
        Assert.Equal("heroic", b.SceneEmotion);
        Assert.Equal("quiet resolve", b.Emotion);
        Assert.Equal("softly", b.Delivery);
        Assert.Equal("a", b.FromShotId);
        Assert.Equal(a.Voice, b.Voice);
        Assert.Contains("calm into quiet resolve", b.Direction);
        Assert.Null(second.Transition("Sam", "echo", "a", a).FromShotId);
        Assert.DoesNotContain("same speaker", second.Transition("Maya", "nova", "a", a).Direction);
    }

    [Fact]
    public void Resolves_generic_speaker_from_this_shots_exact_dialogue_only()
    {
        var t = DateTimeOffset.UtcNow;
        var w = new SceneWorkspace("w", "Film", t, [new("s","Sam","Character"), new("m","Maya","Character")],
            [new(1,"m","speech","“Your idea.”","",t, PromptId: "a"),
             new(2,"m","speech","Welcome.","",t, PromptId: "a")]);
        var performance = ScenePerformance.At(w, Shot("Studio"));
        Assert.Equal("Maya", performance.SpeakerFor(w, "a", "Your idea. Welcome.", "Narrator"));
        Assert.Equal("Maya", performance.SpeakerFor(w, "a", "Your idea.", "Speaker 1"));
        Assert.Equal("Sam", performance.SpeakerFor(w, "a", "Your idea.", "Sam"));
        Assert.Null(performance.SpeakerFor(w, "b", "Your idea.", null));
    }

    [Theory]
    [InlineData("Rain-streaked window. Maya sits composed.", "Gentle rain against glass, urban hum, air conditioning")]
    [InlineData("Studio. <d>Birds sing in the forest.</d>", "Birdsong")]
    [InlineData("A warm orchestral score peaks.", "Orchestral string swell")]
    [InlineData("Quiet studio.", "Traffic outside")]
    public void Rejects_unsupported_sounds(string prompt, string effect)
    {
        var evidence = new SceneSoundEvidence(Shot(prompt), null, null);
        Assert.Null(evidence.Review(new("audio", 3, 0, 2000, effect, "ambience")));
    }

    [Fact]
    public void Keeps_rain_without_adding_city_or_hvac()
    {
        var evidence = new SceneSoundEvidence(Shot("Rain taps against the window."), null, null);
        var result = evidence.Review(new("audio", 3, 0, 2000, "Rain on glass, urban hum, air conditioning", "ambience"));
        Assert.Equal("Soft rain tapping on window glass, heard from inside", result?.Prompt);
    }

    [Theory]
    [InlineData("She stands beside a closed door.", "Door slam")]
    [InlineData("A chair stands in the studio.", "Chair creaking")]
    [InlineData("Maya considers her next steps.", "Footsteps")]
    [InlineData("She walks across the studio.", "Footsteps and applause")]
    [InlineData("A warm wooden floor in a studio.", "Deep wooden floor rumble")]
    [InlineData("A camera glides toward Maya.", "Transition whoosh")]
    public void Props_and_unrelated_actions_do_not_authorize_foley(string shot, string effect)
    {
        var evidence = new SceneSoundEvidence(Shot(shot), null, null);
        Assert.Null(evidence.Review(new("audio", 2, 0, 1800, effect, "sfx")));
    }

    [Fact]
    public void Separates_a_continuous_hum_from_an_unverified_squeak()
    {
        var evidence = new SceneSoundEvidence(Shot("The rack rolls on metal wheels. Soft oven hum."), null, null);
        var bed = evidence.Review(new("audio", 3, 0, 10000, "Soft oven hum and metal wheel sounds", "ambience"));
        var hit = evidence.Review(new("audio", 2, 900, 500, "Metal wheels squeaking", "sfx"));
        Assert.Equal("oven hum", bed?.Prompt);
        Assert.Equal("Metal wheels rolling", hit?.Prompt);
        Assert.Null(evidence.Review(new("audio", 3, 0, 10000, "Engine hum", "ambience")));
    }

    [Fact]
    public void Matching_take_beats_an_unrelated_burst_and_previous_automatic_guesses()
    {
        var shot = Shot("Maya in a studio.") with { TimedEvents = [
            new("user", "sound", "Footstep", new(72, 84, 24), [], "confirmed", "take1"),
            new("cue-auto-sfx-old", "sound", "Thunder", new(0, 500), [], "confirmed", "take1"),
        ]};
        var evidence = new SceneSoundEvidence(shot, null, null, "take1");
        var cue = new SceneTimelineCue("audio", 2, 1600, 2000, "Footstep", "sfx");
        var result = evidence.Review(cue, 10000);
        Assert.Equal(3000, result?.StartMs);
        Assert.Equal(500, result?.DurationMs);
        Assert.Equal(3000, result?.SyncAnchor?.ObservedMs);
        Assert.Null(evidence.Review(cue with { Label = "Thunder" }));
        Assert.Null(new SceneSoundEvidence(shot, null, null, "take2").Review(cue));
    }

    [Fact]
    public void A_single_footfall_stays_short_and_follows_the_matching_visual_action()
    {
        var shot = Shot("Maya walks on a hardwood floor.");
        var evidence = new SceneSoundEvidence(shot, null, new([
            new(1.5, 2, "action-hit", "chair", "Chair creaks", 0.3),
            new(4.25, 4.6, "action-hit", "Maya", "Footstep", 0.9)], ""));
        var result = evidence.Review(new("audio", 2, 1500, 2200, "First footstep", "sfx"));
        Assert.Equal(4250, result?.StartMs);
        Assert.Equal(700, result?.DurationMs);
        Assert.Equal("One soft footstep on wood", result?.Prompt);
    }
}
