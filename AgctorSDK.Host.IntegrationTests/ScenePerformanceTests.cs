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
}
