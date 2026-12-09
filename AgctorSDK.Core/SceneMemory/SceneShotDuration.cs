using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgctorSDK.Core.SceneMemory;

/// <summary>A contiguous shot/clip window on the film timeline (seconds).</summary>
public readonly record struct SceneShotWindow(double StartSec, double EndSec)
{
    public double DurationSec => Math.Max(0, EndSec - StartSec);
}

/// <summary>Reads explicit clip-length instructions, never timings of actions within a scene.</summary>
public static class SceneShotDuration
{
    private const string Amount = @"(?<amount>\d+(?:\.\d+)?)\s*[-\u2010-\u2014]?\s*(?<unit>seconds?|secs?|s|minutes?|mins?|m)\b";
    private const string Clip = @"(?:video|clip|shot|film|animation)\b";
    private static readonly Regex Instructions = new(
        @"(?<![\p{L}\p{N}.])(?:" + Amount + @"[\s-]+(?:(?:cinematic|animated|realistic|live-action|short|long|vertical|horizontal|silent|3D|cartoon)\s+){0,5}" + Clip +
        @"|\b" + Clip + @"\s+(?:(?:should\s+)?(?:lasts?|be|runs?(?:\s+for)?|of)\s+)?" + Amount +
        @"|\b(?:total\s+)?(?:duration|clip\s+length|video\s+length)\s*(?:is|of|:|=)?\s*" + Amount + @")",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // "30-second photorealistic cinematic promo/film/animation/sequence"
    private static readonly Regex FilmTotal = new(
        @"(?<![\p{L}\p{N}.])(?<amount>\d+(?:\.\d+)?)\s*[-\u2010-\u2014]?\s*(?<unit>seconds?|secs?|s|minutes?|mins?|m)\s+(?:(?:photorealistic|cohesive|cinematic|animated|realistic|live-action|short|long|silent|3D|cartoon)\s+){0,6}(?:promo|sequence|film|animation|video)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // "3 continuous 10-second shots" / "3 10s shots"
    private static readonly Regex EqualShots = new(
        @"\b(?<count>\d+)\s+(?:continuous\s+)?(?<amount>\d+(?:\.\d+)?)\s*[-\u2010-\u2014]?\s*(?<unit>seconds?|secs?|s)-?\s*shots?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // "Clip 1 (0-10s)", "Clip 3 (20-30s)"
    private static readonly Regex ClipWindow = new(
        @"\b(?:clip|shot)\s*(?<n>\d+)\s*\(\s*(?<start>\d+(?:\.\d+)?)\s*[-–—]\s*(?<end>\d+(?:\.\d+)?)\s*(?<unit>s|sec|secs|seconds?)?\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static double? Resolve(double? plannedSeconds, string prompt)
    {
        // Explicit metadata, including an edited timeline duration, takes priority.
        if (plannedSeconds.HasValue) return plannedSeconds;
        var values = Instructions.Matches(prompt).Cast<Match>().Select(m =>
            double.Parse(m.Groups["amount"].Value, CultureInfo.InvariantCulture)
            * (m.Groups["unit"].Value.StartsWith("m", StringComparison.OrdinalIgnoreCase) ? 60 : 1))
            .Distinct().ToArray();
        if (values.Length > 1)
            throw new ArgumentException("This prompt specifies more than one clip duration. Set the shot's planned duration explicitly or use one clip length in the prompt.");
        return values.Length == 1 ? values[0] : null;
    }

    /// <summary>
    /// Total film/stage duration. Prefers an explicit total, then N equal-length shots,
    /// then clip windows like Clip 3 (20-30s). Per-shot "10-second shots" alone is not the film length
    /// when a 30-second promo and three 10s clips are specified together.
    /// </summary>
    public static double? ResolveFilm(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return null;
        var windows = ShotWindows(prompt);
        double? fromWindows = windows.Count > 0 ? windows.Max(w => w.EndSec) : null;
        double? fromEqual = EqualShotTotal(prompt);
        double? fromTotal = FilmTotalSeconds(prompt);
        var candidates = new[] { fromWindows, fromEqual, fromTotal }
            .Where(v => v is > 0)
            .Select(v => v!.Value)
            .ToArray();
        if (candidates.Length > 0) return candidates.Max();
        try
        {
            return Resolve(null, prompt);
        }
        catch (ArgumentException)
        {
            return fromTotal ?? fromEqual ?? fromWindows;
        }
    }

    /// <summary>Ordered shot windows from "Clip 1 (0-10s)" or "3 continuous 10-second shots".</summary>
    public static IReadOnlyList<SceneShotWindow> ShotWindows(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return [];
        var labeled = ClipWindow.Matches(prompt).Cast<Match>()
            .Select(m => (
                N: int.TryParse(m.Groups["n"].Value, out var n) ? n : 0,
                Start: ParseAmount(m.Groups["start"].Value, m.Groups["unit"].Value),
                End: ParseAmount(m.Groups["end"].Value, m.Groups["unit"].Value)))
            .Where(x => x.N > 0 && x.End > x.Start)
            .OrderBy(x => x.N)
            .Select(x => new SceneShotWindow(x.Start, x.End))
            .ToList();
        if (labeled.Count >= 2) return labeled;

        var equal = EqualShots.Match(prompt);
        if (equal.Success
            && int.TryParse(equal.Groups["count"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            && count is >= 2 and <= 24)
        {
            var len = ParseAmount(equal.Groups["amount"].Value, equal.Groups["unit"].Value);
            if (len > 0)
            {
                return Enumerable.Range(0, count)
                    .Select(i => new SceneShotWindow(Math.Round(i * len, 3), Math.Round((i + 1) * len, 3)))
                    .ToList();
            }
        }

        return labeled;
    }

    private static double? FilmTotalSeconds(string prompt)
    {
        var m = FilmTotal.Match(prompt);
        if (!m.Success) return null;
        return ParseAmount(m.Groups["amount"].Value, m.Groups["unit"].Value);
    }

    private static double? EqualShotTotal(string prompt)
    {
        var m = EqualShots.Match(prompt);
        if (!m.Success) return null;
        if (!int.TryParse(m.Groups["count"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            || count is < 2 or > 24)
            return null;
        return count * ParseAmount(m.Groups["amount"].Value, m.Groups["unit"].Value);
    }

    private static double ParseAmount(string amount, string unit)
    {
        var value = double.Parse(amount, CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(unit)
            && (unit.StartsWith("min", StringComparison.OrdinalIgnoreCase)
                || string.Equals(unit, "m", StringComparison.OrdinalIgnoreCase)))
            return value * 60;
        return value;
    }
}
