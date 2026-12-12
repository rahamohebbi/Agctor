using System.Text.RegularExpressions;
using AgctorSDK.Core.SceneMemory;

namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>Automatic cues and the model's previous guesses are not independent evidence.</summary>
internal sealed class SceneSoundEvidence
{
    private readonly string evidence;
    private readonly bool quiet;
    private static readonly string[] Sources =
    [
        @"rain(?:fall|ing)?|drizzl\w*", @"traffic|urban|city|vehicles?", @"hvac|air[- ]condition\w*|ventilation",
        @"birds?\w*|chirp\w*", @"crickets?|insects?", @"wind(?:y)?|breeze", @"room tone|room hum",
        @"footsteps?|steps?|walking|walks?|footfalls?", @"door\w*", @"chair|cushion",
        @"bell\w*|chimes?|ding", @"thunder\w*", @"ocean|surf|waves?", @"fire|fireplace|campfire"
    ];

    public SceneSoundEvidence(ScenePromptRecord shot, string? note, SceneVisualCueReport? visuals)
    {
        var text = Regex.Replace(shot.Prompt, @"<d\b[^>]*>.*?</d>|[“""][^”""]*[”""]", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        // A streak on glass describes the image. It doesn't establish ongoing rain.
        text = Regex.Replace(text, @"\brain[- ](?:streaked|spattered|stained|speckled)\b", "", RegexOptions.IgnoreCase);
        var manual = (shot.TimedEvents ?? []).Where(e => e.Kind == "sound" &&
            (e.Protected || e.Status == "planned" && !e.Id.StartsWith("cue-auto-", StringComparison.Ordinal)));
        var actions = (visuals?.Cues ?? []).Where(c => c.Kind == "action-hit").Select(c => c.Description);
        evidence = $"{text} {note} {string.Join(" ", manual.Select(e => e.Description))} {string.Join(" ", actions)}";
        quiet = Has(text + " " + note, @"absolute silence|silent soundtrack|no (?:sound|audio|sfx and ambience)");
    }

    private static bool Has(string text, string pattern) =>
        Regex.IsMatch(text, @"\b(?:" + pattern + @")\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public SceneTimelineCue? Review(SceneTimelineCue cue)
    {
        if (cue.Kind is not ("sfx" or "ambience")) return cue;
        var sound = (cue.Prompt ?? cue.Label).Trim();
        if (quiet || sound.Length == 0 || Has(sound, @"orchestral|musical (?:accent|swell)|score|soundtrack|emotional peak|background music")) return null;
        if (cue.Kind == "ambience" && Has(evidence, @"no ambience|no ambient sound")) return null;
        if (cue.Kind == "sfx" && Has(evidence, @"no sfx|no sound effects")) return null;
        var matches = Sources.Where(pattern => Has(sound, pattern)).ToArray();
        bool Supported(string source) => Has(evidence, source) && !Has(evidence, @"(?:no|without) (?:any )?(?:" + source + ")");
        if (cue.Kind == "ambience" && Has(sound, Sources[0]) && Supported(Sources[0]))
        {
            var rain = Has(evidence, "window|glass") ? "Soft rain tapping on window glass, heard from inside" : "Soft steady rainfall";
            return cue with { Prompt = rain, Label = rain };
        }
        if (matches.Any(source => !Supported(source))) return null;
        if (matches.Length == 0)
        {
            // Preserve uncommon physical sounds when the script actually names their source.
            var words = Regex.Matches(sound, @"[\p{L}]{4,}").Select(m => m.Value.ToLowerInvariant());
            if (!words.Any(w => w is not ("sound" or "effect" or "audio" or "ambient" or "ambience" or "warm" or "soft" or "gentle" or "quiet" or "scene" or "background" or "camera" or "subtle" or "movement" or "atmosphere" or "cinematic") && Has(evidence, w)))
                return null;
        }
        if (Has(sound, @"audio burst|acoustic burst|visual of|measured burst"))
        {
            if (!Has(sound, Sources[7])) return null;
            var step = Has(evidence, @"wood\w*|hardwood") ? "Footstep on wood" : "Footstep on floor";
            return cue with { Prompt = step, Label = step };
        }
        return cue;
    }
}
