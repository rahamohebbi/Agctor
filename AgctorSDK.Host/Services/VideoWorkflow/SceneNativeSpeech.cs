using System.Globalization;
using AgctorSDK.Core.SceneMemory;
using System.Text.RegularExpressions;

namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>Deterministic H3 dialogue conditioning. Never infers speech from arbitrary quoted signs or titles.</summary>
public static partial class SceneNativeSpeech
{
    // Existing H3 blocks are opaque: do not rewrite their spoken text or nested quotation marks.
    // A direction may literally say "use <d> tags". A new opener invalidates
    // the unfinished block. Never consume the next line's tag or language.
    [GeneratedRegex(@"<d>\s*(?:\[(?<language>[^\]\r\n<]+)\]\s*)?(?<words>(?:[^<]|<(?!/?d>))*)</d>", RegexOptions.CultureInvariant)]
    private static partial Regex Dialogue();
    [GeneratedRegex("(?<cue>(?<!sign )(?<!label )(?<!banner )(?<!caption )(?<!subtitle )(?<!screen )\\b(?:says|say|asks|replies|whispers|shouts|narration|voiceover|dialogue|narrator)(?: in an? off-screen voiceover)?\\s*:?\\s*)[\"“](?<words>[^\"”\\r\\n]+)[\"”]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuotedSpeech();
    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();

    [GeneratedRegex(@"\((?:NARRATION|VOICEOVER|VOICE\s+OVER)\s*:\s*(?<words>[^)\r\n]+)\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ParenthesizedNarration();
    [GeneratedRegex(@"\b(?:no\s+(?:on[- ]screen\s+|in[- ]scene\s+)?(?:spoken\s+)?(?:speech|dialogue|talking|voices?|voiceover|voice-over|narration|spoken\s+words)|without\s+(?:any\s+)?(?:on[- ]screen\s+|in[- ]scene\s+)?(?:spoken\s+)?(?:speech|dialogue|talking|voices?|voiceover|voice-over|narration)|silent(?:\s+(?:clip|video|shot|scene))?|dialogue[- ]free|instrumental\s+only|music\s+only|mute\s+speech)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForbidsSpeech();
    [GeneratedRegex(@"\b(?:dialogue|narration|narrator|voiceover|voice-over|voice\s+over|monologue|conversation|speaks?|speaking|spoken|says?|saying|whispers?|whispering|shouts?|shouting|yells?|yelling|asks?|asking|replies?|replying|answers?|answering|tells?\s+(?:him|her|them|us|the)|sings?|singing|greets?|greeting|announces?|talks?|talking)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpeechVerbOrNoun();
    [GeneratedRegex(@"^(?:clip\s+\d+\s*[·\-:]\s*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClipPrefix();
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9 '\-]{0,24}:\s*", RegexOptions.CultureInvariant)]
    private static partial Regex SpeakerPrefix();
    [GeneratedRegex(@"^(?:none|n/a|na|null|nil|empty|undefined|silent|silence|muted|mute|tbd|placeholder|nothing|no\s+(?:spoken\s+)?(?:speech|dialogue|dialog|words|voice|voices|narration|voiceover|voice-over|audio|talking|lines)|none\s+spoken|nothing\s+spoken|dialogue[- ]free|speechless|instrumental(?:\s+only)?|music\s+only|ambience\s+only|sfx\s+only)(?:\s+(?:none|n/a|na|null|silent|silence))*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderSpeech();

    /// <summary>
    /// True when <paramref name="text"/> is empty or a non-spoken placeholder returned by an LLM
    /// (e.g. "None", "Baker: None", "N/A", "Silent", "No dialogue", "(none)", "None None").
    /// </summary>
    public static bool IsPlaceholderSpeechText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        var candidate = ClipPrefix().Replace(text.Trim(), "").Trim();
        var afterSpeaker = SpeakerPrefix().Replace(candidate, "").Trim();
        if (!string.IsNullOrWhiteSpace(afterSpeaker) && afterSpeaker.Length < candidate.Length)
            candidate = afterSpeaker;
        var stripped = candidate.Trim('"', '\'', '“', '”', '(', ')', '[', ']', '{', '}', '.', '!', '?', '-', '—', '–', ':', ';', ',', ' ');
        if (string.IsNullOrWhiteSpace(stripped)) return true;
        return PlaceholderSpeech().IsMatch(stripped);
    }

    /// <summary>
    /// True when the prompt contains actual spoken words (tagged &lt;d&gt; blocks, quoted speech cues,
    /// or parenthesized screenplay narration), rather than only production/mix style notes.
    /// </summary>
    public static bool HasExplicitSpokenLines(string? prompt) =>
        !string.IsNullOrWhiteSpace(prompt) &&
        (Lines(prompt).Count > 0 || ParenthesizedNarration().IsMatch(prompt));

    /// <summary>
    /// True only when the creator's prompt actually requests spoken dialogue, voiceover, or narration.
    /// Visual text on signs/surfaces (e.g. 'the words "Cynelo" appear inscribed on the moon') does NOT count as speech.
    /// When the prompt forbids spoken dialogue (e.g. 'Use no spoken dialogue in the scenes') and provides no
    /// explicit spoken script lines, returns false even if mix notes mention voiceover/narration/captioning.
    /// </summary>
    public static bool RequestsSpeech(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        var hasExplicit = HasExplicitSpokenLines(prompt);
        if (ForbidsSpeech().IsMatch(prompt) && !hasExplicit) return false;
        if (hasExplicit) return true;
        return SpeechVerbOrNoun().IsMatch(prompt);
    }

    public static string LanguageName(string code)
    {
        if (code == "none") return "no speech";
        if (code is "auto" or "unknown") return "not specified";
        try { return CultureInfo.GetCultureInfo(code).EnglishName; }
        catch (CultureNotFoundException) { return code; }
    }
    public static string Format(string prompt, string language)
    {
        if (language is "none" or "auto" or "unknown") return prompt;
        var result = new System.Text.StringBuilder(); var start = 0;
        string Convert(string text) => QuotedSpeech().Replace(text, m =>
            m.Groups["cue"].Value + "<d>[" + LanguageName(language) + "] " + m.Groups["words"].Value + "</d>");
        foreach (Match block in Dialogue().Matches(prompt)) {
            result.Append(Convert(prompt[start..block.Index])).Append(block.Value);
            start = block.Index + block.Length;
        }
        return result.Append(Convert(prompt[start..])).ToString();
    }
    public static IReadOnlyList<string> Lines(string prompt)
    {
        var items = Dialogue().Matches(prompt).Cast<Match>().Select(m => (m.Index, Text:m.Groups["words"].Value)).ToList();
        // Mask tagged dialogue before looking for ordinary speech quotes, preserving offsets.
        var masked = Dialogue().Replace(prompt, m => new string(' ', m.Length));
        items.AddRange(QuotedSpeech().Matches(masked).Cast<Match>().Select(m => (m.Index, m.Groups["words"].Value)));
        return items.OrderBy(x=>x.Index).Select(x=>x.Text).ToArray();
    }
    // A take transcript is timing evidence. It must not replace a script with
    // an ASR error or a line carried over from another shot.
    internal static string Script(ScenePromptRecord shot, string? expected, string? takeId)
    {
        var edits = (shot.TimedEvents ?? [])
            .Where(e => e.Protected && e.Kind == "dialogue" && (e.TakeId == null || e.TakeId == takeId)
                && !IsPlaceholderSpeechText(e.Dialogue))
            .OrderBy(e => e.Timing.Start).Select(e => e.Dialogue!.Trim()).ToArray();
        return edits.Length > 0 ? string.Join(" ", edits) : Script(shot.Prompt, expected);
    }

    internal static string Script(string prompt, string? expected)
    {
        var lines = Dialogue().Matches(prompt).Select(m => m.Groups["words"].Value.Trim())
            .Where(line => !IsPlaceholderSpeechText(line)).ToArray();
        if (lines.Length == 0 && IsPlaceholderSpeechText(expected))
            return string.Join(" ", Lines(prompt).Where(line => !IsPlaceholderSpeechText(line)));
        return lines.Length > 0 ? string.Join(" ", lines) : expected?.Trim() ?? "";
    }

    private static string[] Words(string text) => Tokens().Matches(text.ToLowerInvariant().Replace("’", "").Replace("'", ""))
        .Select(m=>m.Value).ToArray();
    public static bool Matches(string expected, string heard) => Words(expected).SequenceEqual(Words(heard));
    public static string Expected(SceneVideoClip clip) => string.Join(" ", Lines(
        Lines(clip.SpeechInstruction ?? "").Count > 0 ? clip.SpeechInstruction! : clip.Prompt));

    // A single tagged line in a single shot has an unambiguous slot. Never guess
    // where to insert missing speech, move it across cuts, or rewrite visual text.
    internal static string RestoreSingleLine(string prompt, string words)
    {
        var blocks = Dialogue().Matches(prompt);
        if (blocks.Count != 1 || Lines(prompt).Count != 1 || words.Contains('<')) return prompt;
        var span = blocks[0].Groups["words"];
        return prompt[..span.Index] + words + prompt[(span.Index + span.Length)..];
    }

    public static string? PlanConcern(string original, string clarifications, IReadOnlyList<string> clips, IReadOnlyList<int> durations, string language)
    {
        var approved = Lines(clarifications);
        return PlanConcern(approved.Count == 0 ? Lines(original) : approved, clips, durations, language);
    }

    internal static string? PlanConcern(IReadOnlyList<string> approved, IReadOnlyList<string> clips, IReadOnlyList<int> durations, string language)
    {
        if (language is not ("none" or "auto" or "unknown") && clips.Any(p => Dialogue().Matches(p).Any(m =>
            m.Groups["language"].Success
            && !string.Equals(m.Groups["language"].Value, LanguageName(language), StringComparison.OrdinalIgnoreCase))))
            return "The planned dialogue uses a different language from the requested speech. Clarify the intended language before rendering.";
        var planned = clips.SelectMany(Lines).ToArray();
        if (approved.Count > 0 && !Matches(string.Join(" ", approved), string.Join(" ", planned)))
            return "The plan changed or omitted the requested spoken words. Confirm the exact dialogue in quotes, or describe the changes you want. No video has been submitted.";
        // A conservative English planning budget, not a model guarantee. Never shorten approved speech silently.
        if (language == "en") for(var i=0;i<clips.Count;i++) {
            var count=Words(string.Join(" ", Lines(clips[i]))).Length;
            if(count > Math.Max(1, (durations[i]-1)*2))
                return $"Clip {i+1} has {count} spoken words for {durations[i]} seconds. Provide shorter dialogue or start a longer sequence so H3 has time to finish clearly. No video has been submitted.";
        }
        return null;
    }
    public static string RenderPrompt(SceneVideoState state, SceneVideoClip clip)
    {
        var prompt = clip.VideoPrompt!;
        if (clip.NativeSpeechVersion == 0 || state.Input.NarrationMode == "dedicated" || state.ExpectedSpeechLanguage is "none" or "unknown" or "auto") return prompt;
        var source = clip.Prompt;
        var formatted = Format(source, state.ExpectedSpeechLanguage);
        // A creator's explicit replacement line supersedes the old dialogue, not its visuals.
        if (Lines(clip.SpeechInstruction ?? "").Count > 0) {
            formatted = Dialogue().Replace(formatted, "[speech replaced by the approved correction below]") +
                "\n" + Format(clip.SpeechInstruction!, state.ExpectedSpeechLanguage);
        }
        var index = prompt.IndexOf(source, StringComparison.Ordinal);
        return index >= 0 ? prompt[..index] + formatted + prompt[(index + source.Length)..] : prompt;
    }
    public const string Direction = "Speak only tagged dialogue, verbatim and in order, in the tagged language. Use clear diction, natural pacing and one consistent voice per speaker. Finish before the clip ends. Only the active speaker moves their lips. Keep music below speech.";
}
