using System.Text.Json;

namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>Director decisions use checkpointed specialist evidence. No tool calls or synthetic user replies.</summary>
internal static class SceneDirectorPolicy
{
    public static bool Active(SceneVideoState state) =>
        state.ProductionEnabled && state.Input.DirectorMode == true && state.Input.RetakeId == null;

    // Creative overrides, voice replacement and paid narration retain their explicit approvals.
    public static bool SharedMix(SceneVideoState state) =>
        Active(state) && state.AudioEnabled && state.Input.NarrationMode != "dedicated" &&
        !state.SilenceAllAudio && state.Clips.All(c => !c.MuteAllAudio && !c.StripOriginalVocals &&
            !c.RemoveBackgroundAudio && !c.KeepOriginalAudio && !c.AudioReviewRequired &&
            c.ApprovedAudioVersion == null && string.IsNullOrEmpty(c.NarrationText));

    public static int FirstSlot(SceneVideoState state) => state.Input.ReplaceClipIndex ??
        (state.Input.StoryMode == "continue" ? (state.FilmClipCount ?? 0) + 1 : 1);

    public static string Brief(SceneVideoState state) => JsonSerializer.Serialize(new {
        story = state.Input.Prompt,
        direction = state.Clarifications,
        previousContinuousMusic = state.PreviousContinuousMusic,
        shots = state.Clips.Select((clip, i) => new {
            slot = FirstSlot(state) + i, seconds = clip.DurationSeconds,
            action = clip.Prompt.Truncate(600), dialogue = clip.ExpectedSpeechText?.Truncate(500),
            verified = clip.SpeechVerified, visual = clip.Continuity?.Status,
            cues = clip.TimelineCues?.Cues.Take(8).Select(c => new { c.Kind, c.Label, c.StartMs })
        })
    });

    static bool Flag(JsonElement source, string name, bool value) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out var v) &&
        v.ValueKind == (value ? JsonValueKind.True : JsonValueKind.False);

    static double? Number(JsonElement source, string name) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out var v) &&
        v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;

    static bool Clean(JsonElement audio) =>
        Flag(audio, "clipping", false) && Number(audio, "clippedSamples") == 0 &&
        Number(audio, "sampleRate") > 0 && Number(audio, "peakDb") <= 0 &&
        Number(audio, "loudnessDb") is > -55 and < 0;

    // Any absent, inconsistent or uncertain measurement returns control to the creator.
    public static string? Concern(SceneVideoState state)
    {
        if (state.AudioDraft is not { ImprovedAvailable: true, MixHash: { Length: 64 } version } draft ||
            !version.All(Uri.IsHexDigit)) return "The studio did not return a versioned mix.";
        if (state.AudioReview is not { Status: "passed", Concerns.Count: 0 })
            return "The Audio Engineer could not clear this mix.";
        if (state.Clips.Count == 0 || state.Clips.Any(c => !c.Accepted || !c.VisualAccepted ||
            c.Continuity is not { Status: "passed", Concerns.Count: 0 } ||
            c.Continuity.TransitionStatus is "concerns" or "uncertain" || !c.TimelinePrepared ||
            state.SpeechReviewEnabled && c.SpeechVerified != true))
            return "A shot or its dialogue needs confirmation.";
        var evidence = draft.Evidence;
        if (!Flag(evidence, "available", true) || !Flag(evidence, "silenceAll", false) ||
            !evidence.TryGetProperty("master", out var master) || !Clean(master))
            return "The master is silent, clipped or missing measurements.";
        if (state.AudioPlan?.ContinuousMusic == true && !Flag(evidence, "continuousMusic", true))
            return "The requested continuous music was not confirmed.";
        var offset = FirstSlot(state) - 1;
        if (!evidence.TryGetProperty("clips", out var clips) || clips.ValueKind != JsonValueKind.Array ||
            offset < 0 || clips.GetArrayLength() != Math.Max(state.FilmClipCount ?? 0, offset + state.Clips.Count))
            return "The audio report does not match the film.";
        for (var i = 0; i < state.Clips.Count; i++)
        {
            var item = clips[offset + i];
            if (Number(item, "seconds") != state.Clips[i].DurationSeconds ||
                !item.TryGetProperty("prepared", out var prepared) || !Clean(prepared))
                return $"Check timing and levels on clip {offset + i + 1}.";
        }
        if (clips.GetArrayLength() > 1)
        {
            if (!evidence.TryGetProperty("boundaries", out var joins) || joins.ValueKind != JsonValueKind.Array ||
                joins.GetArrayLength() != clips.GetArrayLength() - 1)
                return "The audio transitions could not be verified.";
            foreach (var join in joins.EnumerateArray())
                if (Number(join, "improvedLevelJumpDb") is not (>= 0 and <= 12))
                    return "A cut has a large or unmeasured volume change.";
        }
        var expected = string.Join(" ", state.Clips.Select(c => !string.IsNullOrWhiteSpace(c.ExpectedSpeechText)
            ? c.ExpectedSpeechText : c.Speech?.Transcript)).Trim();
        var transcript = evidence.TryGetProperty("transcript", out var text) && text.ValueKind == JsonValueKind.String
            ? text.GetString() : null;
        if (expected.Length > 0 && (!Flag(evidence, "transcriptReliable", true) ||
            string.IsNullOrWhiteSpace(transcript) || !SceneNativeSpeech.Matches(expected, transcript)))
            return "The finished words could not be matched to the approved dialogue.";
        if (state.ExpectedSpeechLanguage == "none" && !string.IsNullOrWhiteSpace(transcript))
            return "The final mix may contain unexpected speech.";
        return null;
    }
}
