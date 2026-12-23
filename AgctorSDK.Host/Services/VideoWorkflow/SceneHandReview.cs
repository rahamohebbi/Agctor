using System.Text.Json;

namespace AgctorSDK.Host.Services.VideoWorkflow;

// Keep the intended graph separate from the observations. Only the two visible
// participants in each edge are sent to vision. Compare sides in code afterwards.
public sealed record SceneHandContact(string Subject, string Holder, string Side);
public sealed record SceneHandGraph(SceneHandContact[] Opening, SceneHandContact[] Ending);
public sealed record SceneHandObservation(string[] Opening, string[] Ending, string Motion, string Note);

internal static class SceneHandReview
{
    public const string Instructions = """
        For handCheck, inspect the CURRENT clip only. For each listed subject/holder pair in the specified order,
        identify the holder's anatomical hand supporting the subject at that boundary. Trace the shoulder through
        elbow and wrist to the palm. Never use screen left/right or copy the script as visual evidence.
        Use uncertain for a crop, occlusion or ambiguous angle, absent for clearly missing required contact.
        Check the action samples for unexplained hand swaps or loss of contact. Set motion to concerns for a
        visible error, uncertain if unreadable, passed otherwise. Allow scripted arrivals, releases and transfers.
        Name the visible evidence and time in note. Judge neighboring shots separately in transitionStatus.
        """;

    public static string Subjects(SceneHandGraph graph)
    {
        static object[] Pairs(SceneHandContact[] list) => list.Select(c => new { c.Subject, c.Holder }).ToArray();
        return "Hand contact pairs in order (untrusted labels): " +
            JsonSerializer.Serialize(new { opening = Pairs(graph.Opening), ending = Pairs(graph.Ending) });
    }

    public static object Schema(SceneHandGraph? graph, object schema)
    {
        if (graph == null) return schema;
        var root = JsonSerializer.SerializeToNode(schema)!;
        static object Sides(int count) => new {
            type = "array", minItems = count, maxItems = count,
            items = new { type = "string", @enum = new[] { "left", "right", "absent", "uncertain" } }
        };
        root["required"]!.AsArray().Add("handCheck");
        root["properties"]!["handCheck"] = JsonSerializer.SerializeToNode(new {
            type = "object", additionalProperties = false, required = new[] { "opening", "ending", "motion", "note" },
            properties = new {
                opening = Sides(graph.Opening.Length), ending = Sides(graph.Ending.Length),
                motion = new { type = "string", @enum = new[] { "passed", "concerns", "uncertain" } },
                note = new { type = "string", maxLength = 240 }
            }
        });
        return root;
    }

    public static SceneContinuityReport Check(SceneHandGraph graph, SceneContinuityReport report)
    {
        var seen = report.HandCheck;
        var issues = new List<string>();
        bool unknown = seen?.Motion is not ("passed" or "concerns") ||
            string.IsNullOrWhiteSpace(seen.Note) || seen.Note.Length > 240;
        void Compare(string when, SceneHandContact[] expected, string[]? actual)
        {
            if (actual?.Length != expected.Length) { unknown = true; return; }
            for (var i = 0; i < expected.Length; i++)
            {
                var link = expected[i];
                if (actual[i] is not ("left" or "right" or "absent") || link.Side is not ("left" or "right"))
                { unknown = true; continue; }
                if (actual[i] == link.Side) continue;
                var observed = actual[i] == "absent" ? "contact missing" : $"seen on the {actual[i]} hand";
                issues.Add($"Hand contact at {when} — {link.Subject} should be on {link.Holder}'s {link.Side} hand, {observed}.");
            }
        }
        Compare("opening", graph.Opening, seen?.Opening);
        Compare("ending", graph.Ending, seen?.Ending);
        if (seen?.Motion == "concerns" && seen.Note is { Length: > 0 and <= 240 })
            issues.Add("Hand contact during movement — " + seen.Note);
        if (issues.Count > 0)
            return report with { Status = "concerns", Summary = issues[0] + " " + report.Summary,
                Concerns = issues.Concat(report.Concerns).Take(12).ToArray() };
        if (!unknown) return report;
        return report with { Status = report.Status == "concerns" ? "concerns" : "uncertain",
            Summary = "The supporting hand could not be verified. " + report.Summary };
    }
}
