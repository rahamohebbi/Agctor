using System.Text.Json;
using AgctorSDK.Core.Workflows;

namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>Only fixed labels and measurements may enter the event log. No model prose,
/// prompt fragments, provider reasoning, user notes or extra model calls.</summary>
internal static class SceneExchangeBrief
{
    internal static string? Request(string phase, int? slot, SceneVideoState state, bool hasReply, string operation)
    {
        if (hasReply) return "Apply the selected action";
        if (phase == "plan" && state.Input != null) return $"Plan {state.Input.TotalSeconds}s in {state.Input.ClipSeconds}s shots";
        if (phase == "plan-review")
        {
            var action = state.PlanCheckpoint?.PendingCoverage != null ? "Resume the completeness check"
                : state.PlanCheckpoint?.NextPart > 0 ? "Continue from the saved section"
                : "Check the shot against story memory";
            return $"{Label(state, slot)} · {action}";
        }
        return slot != null && phase is "prepare" or "commit" or "submit" or "poll" or "critic" or "speech-check"
            or "take-select" or "restore-take" or "visual-revise" or "motion-plan" or "identity-plan"
            or "camera-plan" or "performance-plan" or "color-check" or "clip-cue-sync"
            ? $"Clip {slot} · {operation}" : null;
    }

    internal static string? Reply(string phase, int? slot, int index, SceneVideoState state, AgentRun run)
    {
        if (phase == "plan" && state.Clips.Count > 0 && run.Phase != "plan")
            return $"Planned {state.Clips.Count} shots";
        if (phase != "plan-review") return null;
        var shot = slot != null ? $"Clip {slot}" : $"Shot {index + 1}";
        if (state.ReviewIndex > index)
            return $"{shot} checked · {state.ReviewIndex}/{state.Clips.Count} shots ready";
        if (state.PlanRecovery is { } retry)
            return $"{shot} · {retry.CompletedSections} sections saved · Retry {retry.Attempt}/{retry.Limit}";
        if (run.Status == "waiting") return $"{shot} · Waiting for your decision";
        if (state.PlanCheckpoint is { Parts.Count: > 0 } checkpoint)
            return $"{shot} · {checkpoint.NextPart}/{checkpoint.Parts.Count} sections saved";
        return null;
    }

    private static string Label(SceneVideoState state, int? slot) =>
        slot != null ? $"Clip {slot}" : $"Shot {state.ReviewIndex + 1}";

    // Describe the actual response, before validation. Never label a model proposal as approved.
    internal static string? ModelReply(string section, JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object) return null;
        if (body.TryGetProperty("done_reason", out var reason) && reason.ValueKind == JsonValueKind.String &&
            reason.GetString() == "length") return $"{section} · Response cut short";
        if (!body.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("content", out var text) || text.ValueKind != JsonValueKind.String ||
            text.GetString() is not { Length: > 0 and <= 64000 } content) return null;
        try
        {
            using var proposal = JsonDocument.Parse(content);
            var data = proposal.RootElement;
            if (data.ValueKind != JsonValueKind.Object) return null;
            var parts = new List<string>();
            void Add(int count, string label)
            {
                if (count > 0) parts.Add($"{count} {label}{(count == 1 ? "" : "s")}");
            }
            int Count(string name) => data.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.GetArrayLength() : 0;
            if (Count("entities") > 0)
            {
                var entities = data.GetProperty("entities").EnumerateArray();
                foreach (var (kind, label) in new[] { ("Character", "character"), ("Object", "prop"), ("Location", "place") })
                    Add(entities.Count(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("kind", out var k)
                        && k.ValueKind == JsonValueKind.String && k.GetString() == kind), label);
            }
            Add(Count("changes"), "change");
            Add(Count("events"), "event");
            Add(Count("questions"), "question");
            if (parts.Count == 0) return null;
            return $"{section} · {string.Join(" · ", parts)}";
        }
        catch (JsonException) { return $"{section} · Incomplete scene data"; }
    }
}
