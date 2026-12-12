using System.Text.RegularExpressions;

namespace AgctorSDK.Core.SceneMemory;

public sealed record CharacterPerformance(string EntityId, string Name, string? Emotion, string? Delivery, string? Voice);
public sealed record SpeechTransition(string SpeakerId, string Speaker, string? FromShotId, string? PreviousVoice,
    string Voice, string? PreviousEmotion, string? Emotion, string? Delivery, string? SceneEmotion, string Direction);

/// <summary>Intent at a shot boundary. Resolve older stories from their original, time-bounded facts.</summary>
public sealed record ScenePerformance(string? Emotion, string? Lighting, IReadOnlyList<CharacterPerformance> Characters)
{
    public static ScenePerformance At(SceneWorkspace workspace, ScenePromptRecord shot)
    {
        if (shot.Performance != null) return shot.Performance;
        var facts = workspace.History.Where(f => !f.IsEvent && f.Sequence <= shot.LastSequence)
            .OrderByDescending(f => f.Sequence).ToArray();
        var entities = shot.DesignSnapshots ?? workspace.Entities;
        var characters = entities.Where(e => e.Kind == "Character" && (e.CreatedAtSequence ?? 0) <= shot.LastSequence).ToArray();
        var ids = characters.Select(e => e.Id).ToHashSet();
        string? Value(string? id, params string[] properties)
        {
            var fact = facts.FirstOrDefault(f => (id == null ? !ids.Contains(f.EntityId) && f.Sequence >= shot.FirstSequence : f.EntityId == id)
                && properties.Contains(f.Property, StringComparer.OrdinalIgnoreCase));
            return fact is { Removed: false } ? Clean(fact.Value) : null;
        }

        var cast = characters.Select(e => new CharacterPerformance(e.Id, e.Name,
            Value(e.Id, "emotion", "expression", "emotional_state"),
            Value(e.Id, "delivery", "speech_style", "tone_of_voice", "vocal_tone"),
            Value(e.Id, "voice", "voice_id") ?? e.Studio?.Defaults?.GetValueOrDefault("voice"))).ToArray();
        var mood = Value(null, "scene_emotion", "scene_mood", "mood", "emotional_tone");
        var text = Regex.Replace(shot.Prompt, @"<d\b[^>]*>.*?</d>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (mood == null)
        {
            var tag = Regex.Match(text, @"\b(?:scene emotion|scene mood|emotional tone|mood)\s*[:=]\s*([^.;\n]{1,90})", RegexOptions.IgnoreCase);
            if (tag.Success) mood = Clean(tag.Groups[1].Value);
            else
            {
                // Only infer an overall tone from explicit scene, score or framing language.
                var tones = Regex.Matches(text, @"\b(uplifting|tense|somber|joyful|melancholic|playful|ominous|hopeful|heroic|peaceful|anxious|serene|suspenseful)\b(?=[^.!?]{0,48}\b(?:music|score|scene|mood|atmosphere|close-up|tone)\b)", RegexOptions.IgnoreCase);
                if (tones.Count > 0) mood = tones[^1].Value.ToLowerInvariant();
            }
        }
        var lighting = Value(null, "lighting");
        return new(mood, lighting, cast);
    }

    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return value[..Math.Min(120, value.Length)];
    }

    // Resolve generic model labels from the words recorded on this shot. Never borrow
    // a speaker from an earlier clip or guess between two people saying the same line.
    public string? SpeakerFor(SceneWorkspace workspace, string shotId, string words, string? suggested)
    {
        var name = suggested?.Trim();
        if (Characters.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) return name;
        if (!string.IsNullOrEmpty(name) && !Regex.IsMatch(name, @"^(?:narrator|voice(?:[ -]?over)?|speaker)(?: \d+)?$", RegexOptions.IgnoreCase))
            return name;
        static string Normalize(string s) => string.Join(" ", s.Trim().Trim('"', '“', '”')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var line = Normalize(words);
        var speakers = workspace.History.Where(f => f.PromptId == shotId && !f.Removed && !f.IsEvent
                && f.Property is "speech" or "dialogue" && !string.IsNullOrWhiteSpace(f.Value))
            .GroupBy(f => f.EntityId)
            .Where(g => g.Any(f => Normalize(f.Value).Equals(line, StringComparison.OrdinalIgnoreCase))
                || string.Join(" ", g.OrderBy(f => f.Sequence).Select(f => Normalize(f.Value))).Equals(line, StringComparison.OrdinalIgnoreCase))
            .Select(g => g.Key).ToArray();
        return speakers.Length == 1 ? Characters.FirstOrDefault(c => c.EntityId == speakers[0])?.Name ?? name : name;
    }

    public SpeechTransition Transition(string speaker, string voice, string? fromShot, SpeechTransition? previous)
    {
        var actor = Characters.FirstOrDefault(c => c.Name.Equals(speaker, StringComparison.OrdinalIgnoreCase));
        var id = actor?.EntityId ?? speaker;
        if (previous?.SpeakerId != id) previous = null;
        var delivery = actor?.Delivery;
        var feeling = actor?.Emotion;
        var direction = previous != null && previous.Voice == voice
            ? "Keep the same speaker, accent, timbre and natural rhythm."
            : "Use the selected voice and a natural conversational rhythm.";
        if (Emotion != null) direction += $" Scene tone: {Emotion}.";
        if (feeling != null) direction += previous?.Emotion is { } prior && prior != feeling
            ? $" Ease from {prior} into {feeling}." : $" Character emotion: {feeling}.";
        if (delivery != null) direction += $" Delivery: {delivery}.";
        return new(id, speaker, previous == null ? null : fromShot, previous?.Voice, voice, previous?.Emotion,
            feeling, delivery, Emotion, direction);
    }
}
