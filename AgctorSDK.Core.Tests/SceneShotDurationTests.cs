using AgctorSDK.Core.SceneMemory;
using Xunit;

namespace AgctorSDK.Core.Tests;

public sealed class SceneShotDurationTests
{
    public const string ThirtySecondThreeShotPromo =
        "cohesive 30-second photorealistic cinematic promo in 3 continuous 10-second shots. Clip 1 (0-10s), Clip 2 (10-20s), Clip 3 (20-30s).";

    [Fact]
    public void ResolveFilm_ThirtySecondPromo_WithThreeTenSecondShots_IsThirtyNotTen()
    {
        Assert.Equal(30, SceneShotDuration.ResolveFilm(ThirtySecondThreeShotPromo));
        var windows = SceneShotDuration.ShotWindows(ThirtySecondThreeShotPromo);
        Assert.Equal(3, windows.Count);
        Assert.Equal(new SceneShotWindow(0, 10), windows[0]);
        Assert.Equal(new SceneShotWindow(10, 20), windows[1]);
        Assert.Equal(new SceneShotWindow(20, 30), windows[2]);
        // Per-clip Resolve ignores "10-second shots" (plural) and the 30s promo noun, so 3D must use ResolveFilm.
        Assert.Null(SceneShotDuration.Resolve(null, ThirtySecondThreeShotPromo));
    }

    [Fact]
    public void ResolveFilm_EqualShotsWithoutTotal_MultipliesCountByLength()
    {
        Assert.Equal(30, SceneShotDuration.ResolveFilm("a bakery in 3 continuous 10-second shots"));
        var windows = SceneShotDuration.ShotWindows("3 continuous 10-second shots");
        Assert.Equal(3, windows.Count);
        Assert.Equal(30, windows[^1].EndSec);
    }

    [Theory]
    [InlineData("The baker waits 12 seconds before opening the oven.")]
    [InlineData("A shot of the baker waiting 12 seconds.")]
    public void ResolveFilm_DoesNotTreatActionTimingsAsFilmLength(string prompt)
    {
        Assert.Null(SceneShotDuration.ResolveFilm(prompt));
        Assert.Empty(SceneShotDuration.ShotWindows(prompt));
    }

    [Fact]
    public void ResolveFilm_SingleClipInstruction_MatchesResolve()
    {
        Assert.Equal(12, SceneShotDuration.ResolveFilm("Create a 12-second cinematic video in a bakery."));
    }
}
