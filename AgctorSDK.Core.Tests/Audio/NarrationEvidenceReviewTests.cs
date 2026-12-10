using System.Text.Json;
using AgctorSDK.Core.Audio;
using Xunit;

namespace AgctorSDK.Core.Tests.Audio;

public sealed class NarrationEvidenceReviewTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, Web);

    [Fact]
    public void Old_failure_blob_stays_a_concern_and_names_the_missing_measurements()
    {
        // This is the report the worker used to write. It cannot show generated, mixed, or dropped.
        var evidence = Json(new
        {
            available = false,
            narrationError = "Narration could not be matched to the approved words.",
            clip = 2
        });

        var review = NarrationEvidenceReview.Review(evidence, previewVersion: null);

        Assert.Equal("concerns", review.Status);
        var text = review.Summary + " " + string.Join(" ", review.Concerns);
        Assert.Contains("could not be matched", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("loudness", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("clipping", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sample rate", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("transcript", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("generated, mixed, or dropped", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("indeterminate", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Measured_mix_passes_without_claiming_the_evidence_was_missing()
    {
        var evidence = Json(new
        {
            available = true,
            narrationVerified = true,
            transcript = "Hello from the garden.",
            processing = new { sampleRate = 48000, loudnessDb = -22.4, clippedSamples = 0, clipping = false },
            preview = new { available = true },
            narration = new[]
            {
                new
                {
                    clip = 1, disposition = "mixed", presentInOutput = true, mixVerified = true,
                    transcript = "Hello from the garden.", sampleRate = 48000, loudnessDb = -22.4,
                    clippedSamples = 0, clipping = false
                }
            }
        });

        Assert.True(NarrationEvidenceReview.TryReview(evidence, "version-1", out var review));
        Assert.Equal("passed", review.Status);
        Assert.Contains("in the output", review.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no audio evidence", review.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(review.Concerns);
    }

    [Fact]
    public void Three_clips_report_each_disposition_instead_of_calling_all_unconfirmed()
    {
        var evidence = Json(new
        {
            available = true,
            processing = new { sampleRate = 48000, loudnessDb = -21.0, clippedSamples = 0, clipping = false },
            preview = new { available = true },
            narration = new object[]
            {
                new { clip = 1, disposition = "mixed", presentInOutput = true, mixVerified = true, transcript = "One.", sampleRate = 48000, loudnessDb = -21.0, clippedSamples = 0 },
                new { clip = 2, disposition = "dropped", presentInOutput = false, mixVerified = false, transcript = "Two.", sampleRate = 48000, loudnessDb = -80.0, clippedSamples = 0, reason = "Narration was generated but is missing from the output mix." },
                new { clip = 3, disposition = "not-produced", presentInOutput = false, mixVerified = false, transcript = (string?)null, sampleRate = 48000, loudnessDb = -180.0, clippedSamples = 0, reason = "No narration energy was generated for this clip." }
            }
        });

        var review = NarrationEvidenceReview.Review(evidence, "version-3");
        var text = review.Summary + " " + string.Join(" ", review.Concerns);

        Assert.Equal("concerns", review.Status);
        Assert.Contains("Clip 1 narration is in the output", text);
        Assert.Contains("Clip 2 narration was generated and then dropped", text);
        Assert.Contains("Clip 3 narration was not produced", text);
        Assert.DoesNotContain("unconfirmed", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no audio evidence", text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Soundtrack_only_evidence_is_left_to_the_model()
    {
        var evidence = Json(new { transcriptAvailable = false, clippedSamples = 0 });
        Assert.False(NarrationEvidenceReview.TryReview(evidence, "version-1", out _));
    }
}
