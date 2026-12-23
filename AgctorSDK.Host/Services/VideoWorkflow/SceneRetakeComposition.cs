using System.Text.RegularExpressions;

namespace AgctorSDK.Host.Services.VideoWorkflow;

/// A camera choice for a single render. The approved shot remains the revision
/// check and the source of all action, speech, timing and Scene Memory facts.
internal static class SceneRetakeComposition
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Pair = @"\b(?:both|two) (?:of )?(?:[\p{L}\d’'-]+ ){0,3}(?:arms|hands)\b";

    internal static bool NeedsBothHands(string note) =>
        Regex.IsMatch(note, Pair, Options) ||
        Regex.IsMatch(note, @"\b(?:other|free) (?:arm|hand)\b", Options) ||
        Regex.IsMatch(note, @"\bleft (?:arm|hand|palm)\b", Options) &&
        Regex.IsMatch(note, @"\bright (?:arm|hand|palm)\b", Options);

    // A standalone "keep both hands visible" already specifies a hold. Do not
    // extend a timed opening beat or a later release into a whole-shot request.
    internal static bool HoldBothHands(string note) => Regex.IsMatch(note,
        @"^(?:please )?keep " + Pair + @" (?:clearly )?(?:visible|in frame|in view)[.!]?$", Options);

    internal static void Plan(SceneVideoState state, SceneVideoClip clip)
    {
        var note = clip.RetakeInstruction;
        clip.ProtectForeground = false;
        if (state.Retake == null || state.Retake.ShotId != clip.ShotId ||
            state.Input.Stage3DStageId != null || state.VerifiedSetBlueprints is { Count: > 0 } ||
            string.IsNullOrWhiteSpace(note) || !SceneBoundaryGuidance.RequiresVisibleEnding(note) ||
            !(NeedsBothHands(note) || Regex.IsMatch(note, @"\b(perched|contact|palm|hands?|held|holding|foreground)\b", Options)) ||
            Regex.IsMatch(note, @"\b(?:tiny|distant|small) (?:figures?|silhouettes?|characters?)\b", Options)) return;

        clip.ProtectForeground = true;
        clip.RetakeFraming = new(clip.RetakeFraming?.Conflicts == true, Blocking(note));
        SceneDirectorRecovery.Record(state, "retake-framing", "Keep the action in the foreground",
            "Pulling too far back would obscure the requested detail.",
            NeedsBothHands(note)
                ? "Frame both hands separately and reveal the background with a small camera arc."
                : "Keep the contact point large in frame and reveal the background with a small camera arc.",
            index: state.Current);
    }

    internal static string Blocking(string note, bool retry = false)
    {
        var view = NeedsBothHands(note)
            ? "Match the opening pose. If a hand starts outside the crop, ease out just enough to reveal it. " +
              "Hold a medium three-quarter shot from the head to just below the lower hand. " +
              "Show each arm from shoulder to fingertips, each hand outlined separately from the torso. " +
              "Keep the character's established materials, proportions and joints on both sides. "
            : "Keep the requested detail large and readable in the foreground. ";
        if (Regex.IsMatch(note, @"\bperched\b", Options))
            view += Regex.IsMatch(note, @"\b(?:hand|palm)\b", Options)
                ? "Keep the perched subject's feet visibly touching the same palm as the hand moves. "
                : "Keep the perched subject's feet visibly touching the same support as it moves. ";
        return view + (retry
            ? "Settle the camera early. Hold subject size and angle steady while light and motion in the background reveal the setting. "
            : "Reveal the setting with a small sideways arc at constant subject distance. ") +
            "Preserve this framing and any requested physical contact through the final frame.";
    }

    // Edit only identifiable camera cues in the action block. Never search the
    // whole prompt, design descriptions, dialogue, or the critic's free text.
    internal static string ForForeground(string prompt, string action)
    {
        var source = action.Trim();
        var start = "SHOT ACTION" + Environment.NewLine;
        if (source.Length == 0 || !prompt.StartsWith(start + source, StringComparison.Ordinal)) return prompt;
        var lines = Regex.Split(source, @"(\r?\n)");
        for (var i = 0; i < lines.Length; i += 2)
        {
            var line = lines[i];
            if (line.IndexOfAny(['<', '>', '"', '“', '”', '«', '»']) >= 0 ||
                Regex.IsMatch(line, @"\b(?:says?|dialogue|speech|narration|voiceover)\s*:", Options)) continue;
            var parts = Regex.Split(line, @"((?<=[.!?])\s+)");
            for (var j = 0; j < parts.Length; j += 2)
            {
                var sentence = parts[j];
                sentence = Regex.Replace(sentence, @"^(?:Begin|Start|Open) (?:directly )?behind (?=[^,.]+,\s*looking\b)",
                    "From the opening view, ease into a medium three-quarter view of ", Options);
                sentence = Regex.Replace(sentence,
                    @"^(?:The )?camera (?:(?:slowly|smoothly) )?(?:pulls back|zooms out|rises|dollies back)" +
                    @"(?: smoothly| slowly)?(?: behind [\p{L} '-]{1,60})?(?: (?:to|into) an? (?:extreme )?wide shot)?" +
                    @"(?=,\s*(?:revealing|showing|opening)\b| to (?:reveal|show)\b|[.!]?$)",
                    "The view opens around the foreground subjects", Options);
                sentence = Regex.Replace(sentence,
                    @"^(?:Two|The|Both) (?:tiny|small|distant) (?:characters|figures|silhouettes)(?= against\b)|" +
                    @"^(?:The |Both )?(?:characters|figures|subjects) (?:shrink (?:into|to)|become|appear) " +
                    @"(?:tiny|small|distant)(?: (?:figures|silhouettes))?(?= against\b|[.!]?$)",
                    "The subjects remain large and distinct in the foreground", Options);
                sentence = Regex.Replace(sentence, @"^Return to an intimate composition behind ",
                    "Hold the medium three-quarter view of ", Options);
                parts[j] = sentence;
            }
            lines[i] = string.Concat(parts);
        }
        return start + string.Concat(lines) + prompt[(start.Length + source.Length)..];
    }
}
