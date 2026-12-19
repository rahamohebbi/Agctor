using AgctorSDK.Core.Workflows;

namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>Checkpoint the exact draft being compared. Deciding on words never approves a render.</summary>
public sealed record SceneDialogueReview(string[] Requested, string[] Proposed, string[] Prompts)
{
    private static string[] RequestedLines(SceneVideoState state)
    {
        if (state.DialogueOverride != null) return state.DialogueOverride;
        var revised = SceneNativeSpeech.Lines(state.Clarifications);
        return (revised.Count > 0 ? revised : SceneNativeSpeech.Lines(state.Input.Prompt)).ToArray();
    }

    internal static string[]? LockedLines(SceneVideoState state)
    {
        if (state.DialogueOverride != null) return state.DialogueOverride;
        if (!state.DialogueRepairAttempted) return null;
        var lines = RequestedLines(state);
        return lines.Length == 0 ? null : lines;
    }

    internal static string? Check(SceneVideoState state, string[] prompts, IReadOnlyList<int> durations)
    {
        var requested = RequestedLines(state);
        var proposed = prompts.SelectMany(SceneNativeSpeech.Lines).ToArray();
        var language = state.ExpectedSpeechLanguage;
        var silent = state.DialogueOverride is [];
        if (silent && !prompts.Any(SceneNativeSpeech.HasExplicitSpokenLines)) return null;
        var mismatch = requested.Length > 0 &&
            !SceneNativeSpeech.Matches(string.Join(" ", requested), string.Join(" ", proposed));
        if (mismatch && requested.Length == 1 && prompts.Length == 1)
        {
            var restored = SceneNativeSpeech.RestoreSingleLine(prompts[0], requested[0]);
            if (SceneNativeSpeech.PlanConcern(requested, [restored], durations, language) == null)
            {
                prompts[0] = restored;
                return null;
            }
        }
        var concern = silent ? "The draft still includes speech. Retry without dialogue." :
            SceneNativeSpeech.PlanConcern(requested, prompts, durations, language);
        if (concern == null) return null;

        // One extra planning tick, persisted across worker restarts. Never submit a render here.
        if (mismatch && !state.DialogueRepairAttempted)
        {
            state.DialogueRepairAttempted = true;
            return "Restoring the spoken lines from your script before plan review.";
        }
        state.DialogueReview = new(requested, proposed, prompts);
        return mismatch ? "The draft still changes or skips spoken words from your script." : concern;
    }

    internal AgentChoice[] Choices(IReadOnlyList<int> durations, string language)
    {
        if (language == "none") return [new("silent", "Retry without speech"), new("cancel", "Stop sequence")];
        var choices = new List<AgentChoice> { new("original", "Retry with my script") };
        if (Proposed.Length > 0 && SceneNativeSpeech.PlanConcern(Proposed, Prompts, durations, language) == null)
            choices.Add(new("accept", "Use draft dialogue"));
        choices.Add(new("edit", "Edit dialogue"));
        choices.Add(new("silent", "Continue without speech"));
        return choices.ToArray();
    }

    internal bool Apply(SceneVideoState state, AgentReply reply)
    {
        if (reply.Choice != "edit" && !string.IsNullOrWhiteSpace(reply.Text)) return false;
        switch (reply.Choice)
        {
            case "accept" when Proposed.Length > 0:
                state.DialogueOverride = Proposed;
                break;
            case "edit":
                var lines = (reply.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (lines.Length == 0 || lines.Any(l => l.Contains('<') || SceneNativeSpeech.IsPlaceholderSpeechText(l))) return false;
                state.DialogueOverride = lines;
                break;
            case "silent":
                state.ExpectedSpeechLanguage = "none";
                state.DialogueOverride = [];
                break;
            case "original":
                // An older checkpoint can include production notes in Requested.
                // Re-parse the source and reuse a matching draft. The normal plan
                // step still validates the language, timing and approval gate.
                var source = RequestedLines(state);
                if (source.Length > 0 && Requested.Any(line => line.Contains("<d>", StringComparison.Ordinal)) &&
                    SceneNativeSpeech.Matches(string.Join(" ", source), string.Join(" ", Prompts.SelectMany(SceneNativeSpeech.Lines))))
                {
                    state.DialogueReview = this with { Requested = source };
                    state.DialogueRepairAttempted = true;
                    return true;
                }
                break;
            default:
                return false;
        }
        if (reply.Choice != "accept") state.DialogueReview = null;
        state.DialogueRepairAttempted = true;
        return true;
    }
}
