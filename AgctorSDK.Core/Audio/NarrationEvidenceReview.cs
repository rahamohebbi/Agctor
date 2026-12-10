using System.Text.Json;

namespace AgctorSDK.Core.Audio;

/// <summary>
/// Measured narration check used by the Audio Engineer actor before any model call.
/// The model has not heard the mix. Disposition, transcript, loudness, clipping, and sample rate are the evidence.
/// </summary>
public static class NarrationEvidenceReview
{
    public sealed record Result(string Status, string Summary, IReadOnlyList<string> Concerns);

    /// <summary>Returns false when this draft is not a narration check, so soundtrack-only reviews still use the model.</summary>
    public static bool TryReview(JsonElement evidence, string? previewVersion, out Result review)
    {
        review = new("concerns", "", []);
        if (evidence.ValueKind != JsonValueKind.Object) return false;
        var error = Text(evidence, "narrationError");
        var stage = Text(evidence, "failureStage");
        var segments = Items(evidence, "narration");
        if (error == null && stage == null && segments.Count == 0) return false;
        review = Review(evidence, previewVersion);
        return true;
    }

    public static Result Review(JsonElement evidence, string? previewVersion)
    {
        var concerns = new List<string>();
        var error = Text(evidence, "narrationError");
        var segments = Items(evidence, "narration");
        var processing = Child(evidence, "processing");
        if (segments.Count == 0)
        {
            // The old worker report was only {available, narrationError, clip}. That cannot be inspected.
            concerns.Add("No per-clip narration evidence was supplied, so no clip can be confirmed as generated, mixed, or dropped.");
            AddMissingMeasurements(evidence, processing, concerns);
            AddPreview(evidence, previewVersion, concerns);
            var missing = string.IsNullOrWhiteSpace(error)
                ? "Narration verification has no audio evidence to inspect."
                : error.Trim() + " Loudness, clipping, sample rate, and a transcript were not supplied.";
            return Finish(concerns, missing);
        }

        var notes = new List<string>();
        var spoken = 0;
        foreach (var segment in segments)
        {
            var clip = segment.TryGetProperty("clip", out var clipNo) && clipNo.TryGetInt32(out var number) ? number.ToString() : "?";
            var disposition = Text(segment, "disposition") ?? "unconfirmed";
            if (disposition == "silent")
            {
                notes.Add($"Clip {clip} is intentionally silent.");
                continue;
            }
            spoken++;
            var transcript = Text(segment, "transcript");
            var present = Bool(segment, "presentInOutput") == true;
            var verified = Bool(segment, "mixVerified") == true && disposition == "mixed" && present && !string.IsNullOrWhiteSpace(transcript);
            var measured = HasMeasurement(segment) || HasMeasurement(processing);
            if (!measured) concerns.Add($"Clip {clip} has no loudness, clipping, and sample rate.");
            if (string.IsNullOrWhiteSpace(transcript)) concerns.Add($"Clip {clip} returned no transcript.");
            if (Clipping(segment)) concerns.Add($"Clip {clip} audio is clipping.");
            // A verified line stays "in the output" even when clipping is also reported.
            if (verified && measured)
                notes.Add($"Clip {clip} narration is in the output (“{Short(transcript!)}”).");
            else
                concerns.Add($"Clip {clip} narration was {Describe(disposition, present)}.{ReasonSuffix(segment)}");
        }

        if (Clipping(processing)) concerns.Add("The output mix is clipping.");
        AddPreview(evidence, previewVersion, concerns);
        if (Bool(evidence, "available") == false && concerns.Count == 0)
            concerns.Add("The mix was not published.");

        if (spoken == 0)
            return Finish(concerns, notes.Count == 0 ? "No narration segments were measured." : string.Join(" ", notes));

        var summary = notes.Count > 0 && concerns.Count == 0
            ? string.Join(" ", notes) + " Loudness, clipping, sample rate, and the transcript were measured."
            : string.Join(" ", notes.Concat(concerns.Take(4)));
        if (string.IsNullOrWhiteSpace(error) == false && Bool(evidence, "available") == false)
            summary = error.Trim() + " " + summary;
        return Finish(concerns, summary);
    }

    private static Result Finish(List<string> concerns, string summary)
    {
        var kept = concerns.Where(item => !string.IsNullOrWhiteSpace(item)).Select(item => Short(item.Trim(), 500)).Distinct().Take(12).ToArray();
        var status = kept.Length == 0 ? "passed" : "concerns";
        return new(status, Short(string.IsNullOrWhiteSpace(summary) ? "Narration evidence was reviewed." : summary.Trim(), 1500), kept);
    }

    private static string Describe(string disposition, bool present) => disposition switch
    {
        "generated" => "generated but not in the output",
        "dropped" => "generated and then dropped from the output",
        "masked" => "in the output but not intelligible",
        "mixed" when present => "in the output but not confirmed against the approved words",
        "mixed" => "mixed without a confirmed presence flag",
        "not-produced" => "not produced",
        _ => "unconfirmed"
    };

    private static string ReasonSuffix(JsonElement segment)
    {
        var reason = Text(segment, "reason");
        return string.IsNullOrWhiteSpace(reason) ? "" : " " + reason.Trim();
    }

    private static void AddMissingMeasurements(JsonElement evidence, JsonElement processing, List<string> concerns)
    {
        if (!HasMeasurement(evidence) && !HasMeasurement(processing))
        {
            concerns.Add("No loudness measurement was supplied.");
            concerns.Add("No clipping measurement was supplied.");
            concerns.Add("No sample rate was supplied.");
        }
        if (string.IsNullOrWhiteSpace(Text(evidence, "transcript")) && Items(evidence, "narration").Count == 0)
            concerns.Add("No transcript was returned.");
    }

    private static void AddPreview(JsonElement evidence, string? previewVersion, List<string> concerns)
    {
        var preview = Child(evidence, "preview");
        var previewAvailable = preview.ValueKind == JsonValueKind.Object ? Bool(preview, "available") : null;
        var reason = preview.ValueKind == JsonValueKind.Object ? Text(preview, "reason") : null;
        if (Bool(evidence, "available") == false || (previewAvailable == false && Text(evidence, "failureStage") != null))
            concerns.Add(string.IsNullOrWhiteSpace(reason) ? "No preview was published, so the new mix cannot be played." : reason!);
        else if (previewAvailable == true && string.IsNullOrWhiteSpace(previewVersion))
            concerns.Add("A clip preview was measured but no preview version was saved, so playback cannot open it.");
    }

    private static bool HasMeasurement(JsonElement obj) =>
        obj.ValueKind == JsonValueKind.Object && Number(obj, "sampleRate") != null
        && (Number(obj, "loudnessDb") ?? Number(obj, "rmsDb")) != null && Number(obj, "clippedSamples") != null;

    private static bool Clipping(JsonElement obj) =>
        obj.ValueKind == JsonValueKind.Object && (Bool(obj, "clipping") == true || Number(obj, "clippedSamples") is > 0);

    private static JsonElement Child(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var child) ? child : default;

    private static List<JsonElement> Items(JsonElement obj, string name)
    {
        var child = Child(obj, name);
        return child.ValueKind == JsonValueKind.Array ? child.EnumerateArray().ToList() : [];
    }

    private static string? Text(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool? Bool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;

    private static double? Number(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number : null;

    private static string Short(string text, int limit = 80) => text.Length <= limit ? text : text[..limit];
}
