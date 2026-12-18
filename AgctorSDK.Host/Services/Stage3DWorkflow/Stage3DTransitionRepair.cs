using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgctorSDK.Core.Utils;

namespace AgctorSDK.Host.Services.Stage3DWorkflow;

/// <summary>Repair only verified subject loss at the ends of a cross-target blend.</summary>
internal static class Stage3DTransitionRepair
{
    private static readonly Regex ContinuousCamera = new(
        @"\b(?:(?:one|single|continuous|unbroken|uninterrupted)[- ](?:continuous |unbroken |uninterrupted )?(?:take|shot|camera move)|(?:no|without|avoid) (?:any |hard |jump |camera )?cuts?|do not cut|never cut|smooth transitions?|blend (?:all|between) shots)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool TryApply(SceneStage3DState state)
    {
        if (state.LatestDiagnostics is not { } report ||
            !JsonElementValues.TryArray(report, "shots", out var telemetry) ||
            !JsonElementValues.TryArray(report, "issues", out var issues) ||
            ContinuousCamera.IsMatch(state.Input.Prompt ?? "") || ContinuousCamera.IsMatch(state.GuidanceNote ?? ""))
            return false;

        // Older saved runs collapsed duplicate repair codes. Recover all affected IDs
        // from the compiler report, including when a separate angle warning is present.
        var affected = issues.EnumerateArray()
            .Where(i => JsonElementValues.ReadString(i, "code") == "target_out_of_frame")
            .Select(i => JsonElementValues.ReadString(i, "shotId")).Distinct().ToArray();
        if (affected.Length == 0 || affected.Any(string.IsNullOrWhiteSpace)) return false;

        var draft = Stage3DOllamaHelper.CloneDraftOrDefault(state);
        if (draft["shots"] is not JsonArray shots) return false;
        var ordered = shots.OfType<JsonObject>().OrderBy(s => s["startSec"]?.GetValue<double>()).ToArray();
        var cuts = new HashSet<int>();
        foreach (var shotId in affected)
        {
            int index = Array.FindIndex(ordered, s => s["id"]?.ToString() == shotId);
            if (index < 0) return false;
            var target = ordered[index]["targetEntityId"]?.ToString();
            var trace = telemetry.EnumerateArray().FirstOrDefault(s =>
                JsonElementValues.ReadString(s, "shotId") == shotId);
            if (string.IsNullOrWhiteSpace(target) || JsonElementValues.ReadString(trace, "targetEntityId") != target ||
                !JsonElementValues.TryArray(trace, "samples", out var samples)) return false;

            bool? Visible(string label)
            {
                var sample = samples.EnumerateArray().FirstOrDefault(s => JsonElementValues.ReadString(s, "label") == label);
                if (!JsonElementValues.TryArray(sample, "projections", out var projections)) return null;
                var projection = projections.EnumerateArray().FirstOrDefault(p => JsonElementValues.ReadString(p, "entityId") == target);
                return JsonElementValues.TryProperty(projection, "inFrame", out var flag) &&
                    flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean() : null;
            }

            // A missing subject mid-shot needs a camera replan, not a transition edit.
            if (Visible("middle") != true) return false;
            bool opening = Visible("opening") == false, ending = Visible("ending") == false;
            if (!opening && !ending) return false;
            if (opening) cuts.Add(index);
            if (ending) cuts.Add(index + 1);
        }

        // Continuity belongs to the incoming shot even when the outgoing shot failed.
        foreach (var index in cuts)
        {
            if (index <= 0 || index >= ordered.Length) return false;
            var left = ordered[index - 1];
            var right = ordered[index];
            if (left["cameraEdited"]?.GetValue<bool>() == true || right["cameraEdited"]?.GetValue<bool>() == true ||
                right["continuityIn"]?.ToString() != "Blend" ||
                string.IsNullOrWhiteSpace(left["targetEntityId"]?.ToString()) ||
                string.IsNullOrWhiteSpace(right["targetEntityId"]?.ToString()) ||
                left["targetEntityId"]?.ToString() == right["targetEntityId"]?.ToString()) return false;
            right["continuityIn"] = "Cut";
            right["explicitCutIn"] = true; // Preserve the cut through Cynelo3D's continuity guard.
        }

        state.DraftDocument = JsonSerializer.SerializeToElement(draft);
        return true;
    }
}
