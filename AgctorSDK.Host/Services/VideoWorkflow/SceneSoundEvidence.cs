using System.Text.RegularExpressions;
using AgctorSDK.Core.SceneMemory;

namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>Automatic cues and the model's previous guesses are not independent evidence.</summary>
internal sealed class SceneSoundEvidence
{
    private readonly string evidence;
    private readonly bool quiet;
    private readonly SceneTimedEvent[] events;
    private readonly SceneVisualCue[] hits;
    private const string Rain = @"rain(?:fall|ing)?|drizzl\w*";
    private const string Steps = @"footsteps?|steps?|walking|walks?|footfalls?|stepp(?:ed|ing)";
    private const string Door = @"doors?|doorway|doorframe";
    private const string Chair = @"chair|cushion";
    private static readonly string[] Actions =
    [
        @"slam\w*", @"creak\w*", @"knock\w*", @"squeak\w*", @"rustl\w*", @"whoosh\w*|swoosh\w*",
        @"click\w*", @"shatter\w*|smash\w*", @"crash\w*", @"applause|clapp\w*", @"siren\w*",
        @"splash\w*", @"bark\w*", @"roar\w*", @"engine\w*", @"explosion\w*|blast\w*|boom\w*",
    ];
    private static readonly string[] Sources =
    [
        Rain, @"traffic|urban|city|vehicles?", @"hvac|air[- ]condition\w*|ventilation",
        @"birds?\w*|chirp\w*", @"crickets?|insects?", @"wind(?:y)?|breeze", @"room tone",
        Steps, Door, Chair, @"wheels?", @"hum",
        @"bell\w*|chimes?|ding", @"thunder\w*", @"ocean|surf|waves?", @"fire|fireplace|campfire"
    ];

    public SceneSoundEvidence(ScenePromptRecord shot, string? note, SceneVisualCueReport? visuals, string? takeId = null)
    {
        var text = Regex.Replace(shot.Prompt, @"<d\b[^>]*>.*?</d>|[“""][^”""]*[”""]", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        // A streak on glass describes the image. It doesn't establish ongoing rain.
        text = Regex.Replace(text, @"\brain[- ](?:streaked|spattered|stained|speckled)\b", "", RegexOptions.IgnoreCase);
        events = (shot.TimedEvents ?? []).Where(e => e.Kind == "sound" &&
            (e.TakeId == null || e.TakeId == takeId) &&
            (e.Protected || !e.Id.StartsWith("cue-auto-", StringComparison.Ordinal) && e.Status is "planned" or "confirmed"))
            .ToArray();
        hits = (visuals?.Cues ?? []).Where(IsReliableHit).ToArray();
        // Dialogue, old automatic guesses, shot transitions and screen direction are not Foley.
        text = Regex.Replace(text, @"\b(?:step by step|next steps?|camera (?:walks?|steps?)|waves? (?:her|his|their|a) hand)\b", " ", RegexOptions.IgnoreCase);
        evidence = $"{text} {note} {string.Join(" ", events.Select(e => e.Description))} {string.Join(" ", hits.Select(c => c.Description))}";
        quiet = Has(text + " " + note, @"absolute silence|silent soundtrack|no (?:sound|audio|sfx and ambience)");
    }

    private static bool Has(string text, string pattern) =>
        Regex.IsMatch(text, @"\b(?:" + pattern + @")\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsReliableHit(SceneVisualCue c) =>
        c.Kind == "action-hit" && c.Confidence >= 0.7 && double.IsFinite(c.StartSeconds)
        && c.StartSeconds >= 0 && double.IsFinite(c.EndSeconds) && c.EndSeconds > c.StartSeconds
        && !OllamaSceneAudioEngineer.LooksLikeSilentCameraDirection(c.Description);

    public SceneTimelineCue? Review(SceneTimelineCue cue, long maxMs = 3600000)
    {
        if (cue.Kind is not ("sfx" or "ambience")) return cue;
        if (cue.StartMs < 0 || cue.StartMs > maxMs - 250) return null;
        cue = cue with { DurationMs = Math.Clamp(cue.DurationMs, 250, maxMs - cue.StartMs) };
        var sound = (string.IsNullOrWhiteSpace(cue.Prompt) ? cue.Label : cue.Prompt).Trim();
        if (quiet || sound.Length == 0 || Has(sound, @"orchestral|musical (?:accent|swell)|score|soundtrack|emotional peak|background music")) return null;
        if (cue.Kind == "ambience" && Has(evidence, @"no ambience|no ambient sound")) return null;
        if (cue.Kind == "sfx" && Has(evidence, @"no sfx|no sound effects")) return null;
        if (Has(sound, @"cut to|scene change|motion window|emotional beat|posture|weight shift|gaze|camera (?:pan|angle|move\w*|zoom\w*)|mouth movement\w*")) return null;
        if (Has(sound, "transition") && !Has(evidence, "transition")) return null;

        if (Has(sound, Door) && !Has(evidence, @"opens?|opening|closes?|closing|shuts?|shutting|slam\w*|knock\w*|creak\w*|latch\w*")) return null;
        if (Has(sound, Chair) && !Has(evidence, @"sit(?:s|ting)? down|sits? on|sat down|creak\w*|scrap\w*|squeak\w*|rustl\w*|cushion compress\w*")) return null;
        bool Supported(string source) => Has(evidence, source) && !Has(evidence, @"(?:no|without|avoid|mute|remove) (?:any |more |audible |additional |the )?(?:" + source + ")");
        if (cue.Kind == "ambience" && Has(sound, Rain) && Supported(Rain))
        {
            var rain = Has(evidence, "window|glass") ? "Soft rain tapping on window glass, heard from inside" : "Soft steady rainfall";
            sound = rain;
            cue = cue with { Prompt = rain, Label = rain };
        }
        // Keep a named continuous source separate from a one-off action.
        else if (cue.Kind == "ambience" && Regex.Match(sound, @"\b([\p{L}]+ hum)\b", RegexOptions.IgnoreCase) is { Success: true } hum)
        {
            if (!Supported(hum.Value)) return null;
            sound = hum.Value;
            cue = cue with { Prompt = sound, Label = sound };
        }
        // Rolling contact is supported by the action. A squeak needs separate evidence.
        if (cue.Kind == "sfx" && Supported("wheels?") && Supported(@"roll\w*") &&
            Has(sound, "wheels?") && Has(sound, @"squeak\w*") && !Has(evidence, @"squeak\w*"))
        {
            sound = Has(evidence, "metal wheels?") ? "Metal wheels rolling" : "Wheels rolling";
            cue = cue with { Prompt = sound, Label = sound };
        }
        var matches = Sources.Where(pattern => Has(sound, pattern)).ToArray();
        if (Actions.Any(a => Has(sound, a) && !Supported(a))) return null;
        if (matches.Any(source => !Supported(source))) return null;
        if (matches.Length > 1 && !Has(evidence, Regex.Escape(sound)) && !events.Any(e => e.Description.Equals(sound, StringComparison.OrdinalIgnoreCase))) return null;
        // One shared adjective, character or prop is too weak to justify a new sound.
        var words = Regex.Matches(sound, @"[\p{L}]{4,}").Select(m => m.Value.ToLowerInvariant())
            .Where(w => !Has(w, @"sound\w*|effect\w*|audio|ambient|ambience|warm|soft\w*|gentl\w*|quiet\w*|scene|background|camera|subtle|movement|atmosphere|cinematic|studio|with|from|into|that|this|near|under|through|wood\w*|floor|window|glass"))
            .Distinct().ToArray();
        bool SameSource(string description) => matches.Length > 0
            ? matches.All(m => Has(description, m))
            : description.Equals(sound, StringComparison.OrdinalIgnoreCase) ||
              words.Count(w => Has(description, w)) >= 2 || Actions.Any(a => Has(sound, a) && Has(description, a));
        if (matches.Length == 0 && !SameSource(evidence) && !events.Any(e => SameSource(e.Description))
            && !hits.Any(h => SameSource(h.Description))) return null;

        var saved = events.Where(e => SameSource(e.Description) && e.Timing.StartSeconds * 1000 < maxMs)
            .OrderByDescending(e => e.Protected).ThenByDescending(e => e.Status == "confirmed")
            .ThenBy(e => Math.Abs((long)(e.Timing.StartSeconds * 1000) - cue.StartMs)).FirstOrDefault();
        var hit = hits.Where(h => h.StartSeconds * 1000 < maxMs && SameSource(h.Description))
            .MinBy(h => Math.Abs(h.StartSeconds * 1000 - cue.StartMs));
        if (saved == null && hit == null && cue.SyncAnchor is { Confidence: 0 }) return null;
        if (saved != null || cue.Kind == "sfx" && hit != null)
        {
            // A matching timecoded event wins over an unrelated peak in the soundtrack.
            var start = saved != null ? (long)Math.Round(saved.Timing.StartSeconds * 1000)
                : (long)Math.Round(hit!.StartSeconds * 1000);
            start = Math.Clamp(start, 0, maxMs - 250);
            var length = saved == null ? cue.DurationMs : (long)Math.Round((saved.Timing.EndSeconds - saved.Timing.StartSeconds) * 1000);
            cue = cue with { StartMs = start, DurationMs = Math.Clamp(length, 250, maxMs - start),
                SyncAnchor = saved != null
                    ? new("scene-memory", start, 1, saved.Description, "Scene Memory")
                    : new("visual-cue", start, hit!.Confidence, hit.Description, "Visual Critic") };
        }
        if (Has(sound, Steps) && saved == null && !Has(sound, @"knock\w*|clap\w*|squeak\w*|creak\w*"))
        {
            if (cue.Kind == "ambience") return null;
            var surface = Has(evidence, @"wood\w*|hardwood") ? " on wood" :
                Has(evidence, @"stone|gravel|carpet|concrete|grass|tile\w*") ?
                    " on " + Regex.Match(evidence, @"\b(stone|gravel|carpet|concrete|grass|tile\w*)\b", RegexOptions.IgnoreCase).Value : "";
            var single = !Has(sound, "steps|footsteps|footfalls") && Has(sound, @"single|one|first|footstep|step|footfall") || cue.DurationMs < 850;
            var step = (single ? "One soft footstep" : "Soft measured footsteps") + surface;
            return cue with { Prompt = step, Label = step, DurationMs = single ? Math.Min(700, cue.DurationMs) : cue.DurationMs };
        }
        if (Has(sound, @"audio burst|acoustic burst|visual of|measured burst")) return null;
        return cue;
    }
}
