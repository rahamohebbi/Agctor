using System.Text.Json;
using AgctorSDK.Core.Utils;
using Xunit;

namespace AgctorSDK.Core.Tests;

/// <summary>
/// JsonElement.TryGetDouble on JSON null throws InvalidOperationException (Number vs Null).
/// 3D Director commit (3/3) hit this on diagnostics.shots[].transitionDurationSec after
/// the 30s timeline specialists started writing null for the first shot's blend window.
/// </summary>
public sealed class JsonElementNumbersTests
{
    [Fact]
    public void TryGetDouble_OnJsonNull_ThrowsNumberVsNull()
    {
        using var doc = JsonDocument.Parse("""{"transitionDurationSec":null}""");
        var el = doc.RootElement.GetProperty("transitionDurationSec");
        var ex = Assert.Throws<InvalidOperationException>(() => el.TryGetDouble(out _));
        Assert.Contains("Number", ex.Message);
        Assert.Contains("Null", ex.Message);
    }

    [Fact]
    public void Read_NullDurationAndShotTimes_UseFallbacks()
    {
        using var doc = JsonDocument.Parse("""
            {
              "durationSec": null,
              "shots": [
                { "startSec": null, "endSec": null, "transitionDurationSec": null, "lensMm": null },
                { "startSec": 10, "endSec": 20, "transitionDurationSec": 1.4, "lensMm": 50 }
              ]
            }
            """);
        var root = doc.RootElement;
        Assert.Equal(10, JsonElementNumbers.Read(root, "durationSec", 10));
        Assert.Null(JsonElementNumbers.ReadNullable(root, "durationSec"));

        var shot0 = root.GetProperty("shots")[0];
        Assert.Equal(0, JsonElementNumbers.Read(shot0, "startSec", 0));
        Assert.Equal(5, JsonElementNumbers.Read(shot0, "endSec", 5));
        Assert.Null(JsonElementNumbers.ReadNullable(shot0, "transitionDurationSec"));
        Assert.Equal(35, JsonElementNumbers.Read(shot0, "lensMm", 35));

        var shot1 = root.GetProperty("shots")[1];
        Assert.Equal(10, JsonElementNumbers.Read(shot1, "startSec", 0));
        Assert.Equal(20, JsonElementNumbers.Read(shot1, "endSec", 5));
        Assert.Equal(1.4, JsonElementNumbers.ReadNullable(shot1, "transitionDurationSec"));
        Assert.Equal(50, JsonElementNumbers.Read(shot1, "lensMm", 35));
    }

    [Fact]
    public void ReadInt_NullRevision_UsesFallback()
    {
        using var doc = JsonDocument.Parse("""{"revision":null}""");
        Assert.Equal(1, JsonElementNumbers.ReadInt(doc.RootElement, "revision", 1));
    }

    [Fact]
    public void TryDouble_OnNumber_Succeeds()
    {
        using var doc = JsonDocument.Parse("30");
        Assert.True(JsonElementNumbers.TryDouble(doc.RootElement, out var d));
        Assert.Equal(30, d);
    }
}
