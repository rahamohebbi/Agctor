using AgctorSDK.Core.SceneMemory;
using Xunit;

namespace AgctorSDK.Core.Tests;

public sealed class DownstreamModelWordsTests
{
    [Fact]
    public void Guidance_keeps_speech_music_picture_and_sound_in_separate_words()
    {
        var text = DownstreamModelWords.Guidance;
        Assert.Contains("Video reads the picture", text);
        Assert.Contains("<d>[Language]", text);
        Assert.Contains("Music:", text);
        Assert.Contains("Sound:", text);
        Assert.Contains("emotional peak", text);
        Assert.Contains("soft and calm", text);
        Assert.Contains("instrumental, no vocals", text);
    }
}
