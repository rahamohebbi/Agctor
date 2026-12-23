using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgctorSDK.Host.Services.VideoWorkflow;

public sealed record FilmSignal(string Kind, double Seconds, double EndSeconds);
public sealed record FilmScan(int Frames, double Seconds, IReadOnlyList<FilmSignal> Signals);
public sealed record FilmFinding(string Status, string Note, double? At = null);
public sealed record FilmTake(int Attempt, string JobId, string Status, int Frames, string Summary,
    Dictionary<string, FilmFinding> Findings, IReadOnlyList<FilmSignal> Signals, string? VideoUrl,
    string? LastFrameUrl, string? VideoPrompt, string? ReplacesJobKey, string? SpeechInstruction, string? SoundNote = null, string? SyncNote = null,
    string? RetakeInstruction = null, RetakeFraming? RetakeFraming = null, bool ProtectForeground = false);

/// <summary>Specialists share one vision pass. The Director retains control over accepting a take.</summary>
public static class SceneFilmQuality
{
    public static readonly string[] Axes = ["motion", "identity", "anatomy", "photography", "performance", "design", "color", "editing", "audience"];
    public static string Brief(string phase, SceneVideoState state, SceneVideoClip clip)
    {
        var cast = clip.Performance?.Characters ?? [];
        var participants = clip.PlanDetails?.Participants.Where(p => p.Kind.Equals("Character", StringComparison.OrdinalIgnoreCase)).Select(p => p.Name).ToArray();
        var actors = cast.Where(a => participants == null || participants.Contains(a.Name, StringComparer.OrdinalIgnoreCase)).Take(4).ToArray();
        var previous = state.Current > 0 ? state.Clips[state.Current-1] : null;
        var stage = state.VerifiedSetBlueprints is { Count: > 0 } || state.Input.Stage3DStageId != null;
        var seconds = clip.DurationSeconds;
        var lighting = clip.Performance?.Lighting;
        var movement = SceneBoundaryGuidance.IncomingCamera(state);
        return phase switch {
            "design-plan" => SetDirection(clip),
            "motion-plan" => (stage ? "Respect the approved 3D paths, contact points and clearances. " : "") +
                (seconds < 5 ? "Favor a single readable action. " : "Let each motion settle before the next contact. ") +
                "Route movement around solid objects. Keep feet planted under load and props fixed until touched.",
            "identity-plan" => participants is { Length: 0 } ? "Preserve object scale, surface detail and set geometry." :
                "Match approved references and incoming frame for " +
                (actors.Length == 0 ? "recurring subjects" : string.Join(", ", actors.Select(a => Short(a.Name)))) +
                ". Hold facial proportions, hair, wardrobe, prop ownership and set geography unless scripted to change. " +
                "Keep each limb attached to its own body. When one hand carries something, preserve the free arm and hand independently, clear of the torso in wide shots.",
            "camera-plan" => (stage ? "Follow the locked 3D lens, composition and camera path." :
                movement is { } m ? $"Carry the incoming {Short(m.Movement)} at {Short(m.Speed)} speed unless a cut is scripted." :
                state.Current == 0 && state.Input.StoryMode != "continue" ? "Establish subject and geography with a clear silhouette and motivated framing." :
                "Preserve screen direction, eyelines and headroom through the cut.") +
                (string.IsNullOrWhiteSpace(lighting) ? " Maintain motivated light and consistent exposure." : $" Preserve the approved lighting: {Short(lighting)}."),
            "performance-plan" => participants is { Length: 0 } ? "" :
                string.Join(" ", actors.Where(a => !string.IsNullOrWhiteSpace(a.Emotion)).Select(a => {
                    var prior = previous?.Performance?.Characters.FirstOrDefault(c => c.EntityId == a.EntityId)?.Emotion;
                    var from = prior != null && prior != a.Emotion ? $" from {Short(prior)}" : "";
                    return $"{Short(a.Name)}: ease{from} into {Short(a.Emotion)} through gaze and posture.";
                })) + " Where performers are present, allow a natural breath and a reaction beat. Preserve approved dialogue and timing.",
            _ => throw new ArgumentOutOfRangeException(nameof(phase))
        };
    }

    static string SetDirection(SceneVideoClip clip)
    {
        var set = clip.PlanDetails?.Participants.Where(p => p.Kind is "Object" or "Location" or "Prop")
            .Select(p => Short(p.Name)).Distinct().Take(4).ToArray() ?? [];
        return set.Length == 0 ? "" : $"Maintain scale, material and spatial relationships for {string.Join(", ", set)}. Keep the action path legible.";
    }

    // Raw signal peaks are prompts for human inspection, never inferred physical violations.
    public static void InspectCut(SceneVideoClip clip, string axis)
    {
        var findings = clip.Continuity?.Findings;
        if (findings == null || !findings.TryGetValue(axis, out var result) || result?.Status != "passed") return;
        var signal = clip.Scan?.Signals?.FirstOrDefault(s => s != null && (axis == "color" ? s.Kind == "flash" : s.Kind is "jump" or "hold"));
        if (signal == null) return;
        findings[axis] = new("uncertain", signal.Kind switch {
            "flash" => "Confirm that this exposure change is motivated by a light source.",
            "hold" => "Check whether the pause is deliberate or motion freezes mid-action.",
            _ => "Check whether this sudden change is an intentional cut."
        }, signal.Seconds);
    }

    public static void InspectStory(SceneVideoState state, SceneVideoClip clip)
    {
        if (state.Current == 0 || clip.Continuity?.Findings is not { } findings) return;
        var previous = state.Clips[state.Current-1];
        var now = clip.Boundary?.Ending;
        var before = previous.Boundary?.Ending;
        if (now is not { Status: "observed" } || before is not { Status: "observed" } ||
            now.CompletedActions.Length < 12 || !now.CompletedActions.Equals(before.CompletedActions, StringComparison.OrdinalIgnoreCase) ||
            !now.Position.Equals(before.Position, StringComparison.OrdinalIgnoreCase) ||
            findings.GetValueOrDefault("audience")?.Status != "passed") return;
        findings["audience"] = new("uncertain", "Both shots end with the same action and position. Check that the story advances.");
    }

    public static string? SoundDirection(SceneVideoClip clip)
    {
        var hits = clip.VisualCues?.Cues.Where(c => c.Kind == "action-hit" && c.Confidence >= .65 &&
            c.StartSeconds >= 0 && c.StartSeconds < clip.DurationSeconds).OrderBy(c => c.StartSeconds).Take(4)
            .Select(c => FormattableString.Invariant($"{Short(c.Description)} at {c.StartSeconds:0.##}s")).ToArray();
        return hits is { Length: > 0 } ? "Suggested sound cues · " + string.Join(" · ", hits) : null;
    }

    public static string? SyncConcern(SceneVideoClip clip)
    {
        // Compare a single visible speaking span with verified words. Do not judge off-screen narration.
        var speech = clip.Speech;
        var mouths = clip.VisualCues?.Cues.Where(c => c.Kind == "lip-sync" && c.Confidence >= .7).ToArray();
        if (clip.SpeechVerified != true || speech?.Words is not { Count: > 0 } words || mouths is not { Length: 1 }) return null;
        var span = mouths[0];
        if (span.StartSeconds < 0 || span.EndSeconds <= span.StartSeconds || span.EndSeconds > clip.DurationSeconds) return null;
        if (words.Any(w => w.EndSeconds >= span.StartSeconds - .35 && w.StartSeconds <= span.EndSeconds + .35)) return null;
        return FormattableString.Invariant($"Check sync around {span.StartSeconds:0.##}s. Visible speech and recognized words do not overlap.");
    }

    static string Short(string? s) => string.IsNullOrWhiteSpace(s) ? "" :
        s.Trim().Replace('\n',' ').Replace('\r',' ')[..Math.Min(80, s.Trim().Length)];

    public static object Schema(object schema, bool enabled, bool checkCreator = false)
    {
        if (!enabled && !checkCreator) return schema;
        var root = JsonSerializer.SerializeToNode(schema)!;
        if (checkCreator)
        {
            root["required"]!.AsArray().Add("creatorCheck");
            root["properties"]!["creatorCheck"] = JsonSerializer.SerializeToNode(new {
                type = "object", additionalProperties = false, required = new[] { "status", "note" },
                properties = new {
                    status = new { type = "string", @enum = new[] { "passed", "concerns", "uncertain" } },
                    note = new { type = "string", maxLength = 240 }
                }
            });
        }
        if (!enabled) return root;
        var properties = new JsonObject();
        foreach (var axis in Axes)
            properties[axis] = JsonSerializer.SerializeToNode(new { type = "object", additionalProperties = false,
                required = new[] {"status", "note", "at"}, properties = new {
                    status = new {type = "string", @enum = new[] {"passed","concerns","uncertain","na"}},
                    note = new {type = "string", maxLength = 180},
                    at = new { type = new[] { "number", "null" } }
                }});
        root["required"]!.AsArray().Add("findings");
        root["properties"]!["findings"] = new JsonObject { ["type"]="object", ["additionalProperties"]=false,
            ["required"]=JsonSerializer.SerializeToNode(Axes), ["properties"]=properties };
        return root;
    }

    public const string AnatomyReview = """
        Compare each character's anatomy across the current samples with Scene Memory, reference images and scripted changes.
        Check limb count, attachments, left/right continuity and proportions. Check the free limb separately from one holding a subject.
        Respect nonhuman bodies, asymmetry and prosthetics. Never assume a human body. A crop or natural occlusion alone is not a defect.
        Flag only visible missing, extra, fused or detached parts. Name the character, affected part and time, and suggest a local correction.
        """;

    public const string Instructions = """
        Return short, independent findings with evidence and a concrete correction for each issue.
        motion: clearance, occlusion versus penetration, contact and weight. identity: face, hair, outfit, props versus reference and adjacent frames.
        anatomy: assess visible body structure. Use na when no character appears. Use uncertain when a suspected defect cannot be verified.
        photography: framing, focus and motivated camera motion. performance: visible gaze, gesture and reaction versus intended emotion.
        design: layout, scale and prop persistence. color: unwanted shifts in white balance, skin, light and contrast.
        editing: repeated beats, jump cuts and pacing. audience: is the intended action visually legible? Do not predict viewer sentiment.
        A measured signal is a cue to inspect, never proof. Give at in seconds relative to the current shot, null if not localized.
        Use na only for inapplicable criteria, uncertain when obscured. Do not invent a performer, sound or invisible event.
        """;

    public static bool Valid(string axis, FilmFinding? f, double duration) =>
        f != null && (f.Status is "passed" or "uncertain" or "concerns" ||
            f.Status == "na" && axis is "identity" or "anatomy" or "performance" or "editing") &&
        !string.IsNullOrWhiteSpace(f.Note) && f.Note.Length <= 240 &&
        (f.At == null || double.IsFinite(f.At.Value) && f.At >= 0 && f.At <= duration);

    public static void Assess(SceneVideoClip clip, FilmScan? scan)
    {
        var review = clip.Continuity!;
        var findings = new Dictionary<string, FilmFinding>();
        foreach (var axis in Axes)
            findings[axis] = review.Findings?.TryGetValue(axis, out var finding) == true && Valid(axis, finding, clip.DurationSeconds)
                ? finding : new("uncertain", "No reliable assessment. Review this take.");
        var complete = scan is { Frames: >= 3 and <= 1440, Signals: not null } && scan.Seconds == clip.DurationSeconds;
        var signals = complete ? scan!.Signals!.Where(s => s != null && s.Kind is "jump" or "hold" or "flash" &&
            s.Seconds >= 0 && s.EndSeconds >= s.Seconds && s.EndSeconds <= scan.Seconds).Take(6).ToArray() : [];
        var concerns = new List<string>(review.Concerns);
        foreach (var signal in signals)
            concerns.Add(FormattableString.Invariant($"Check possible {signal.Kind} at {signal.Seconds:0.##}s. Preserve intentional cuts and pauses."));
        foreach (var (name, f) in findings.Where(pair => pair.Value.Status == "concerns"))
            concerns.Add($"{name}{(f.At is double t ? FormattableString.Invariant($" at {t:0.##}s") : "")}: {f.Note}");
        bool uncertain = !complete || findings.Values.Any(f => f.Status == "uncertain") || signals.Length != 0;
        var status = review.Concerns.Count > 0 || findings.Values.Any(f => f.Status == "concerns") ||
            review.Status == "concerns" || review.TransitionStatus == "concerns" ? "concerns" :
            review.Status != "passed" || review.TransitionStatus is "uncertain" or "concerns" || uncertain ? "uncertain" : "passed";
        var summary = !complete ? "Full motion scan unavailable. " + review.Summary :
            signals.Length > 0 ? $"Check the {signals[0].Kind} near {signals[0].Seconds:0.##}s. " + review.Summary :
            review.Status == "passed" && status != "passed" ? "Review the crew findings. " + review.Summary : review.Summary;
        clip.Continuity = review with { Status = status, Concerns = concerns.Distinct().Take(20).ToArray(), Summary = summary, Findings = null };
        var take = new FilmTake(clip.RenderAttempt, clip.ProviderJobId!, status, complete ? scan!.Frames : 0,
            summary, findings, signals, clip.VideoUrl, clip.LastFrameUrl, clip.VideoPrompt, clip.ReplacesJobKey, clip.SpeechInstruction,
            RetakeInstruction: clip.RetakeInstruction, RetakeFraming: clip.RetakeFraming, ProtectForeground: clip.ProtectForeground);
        clip.Takes.RemoveAll(x => x.Attempt == take.Attempt);
        clip.Takes.Add(take);
        clip.VisualAccepted = status == "passed";
        clip.RecommendedAttempt = Recommend(clip.Takes);
    }

    public static int? Recommend(IEnumerable<FilmTake> takes) => takes
        .Where(t => t.Status == "passed" && t.Frames > 0 && t.Signals.Count == 0 &&
            Axes.All(a => t.Findings.TryGetValue(a, out var f) && f.Status is "passed" or "na"))
        .Where(t => t.SyncNote == null)
        .OrderByDescending(t => t.Findings.Values.Count(f => f.Status == "passed"))
        .ThenBy(t => t.Attempt).Select(t => (int?)t.Attempt).FirstOrDefault();
}
