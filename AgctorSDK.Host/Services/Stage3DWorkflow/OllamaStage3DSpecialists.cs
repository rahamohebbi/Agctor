using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgctorSDK.Core.Ollama;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Utils;
using AgctorSDK.Core.Workflows;

namespace AgctorSDK.Host.Services.Stage3DWorkflow;

internal static partial class Stage3DOllamaHelper
{
    public static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"\b(?:camera|angle|low[- ]angle|high[- ]angle|eye[- ]level|overhead|bird'?s[- ]eye|dutch[- ]tilt|close[- ]up|wide[- ]shot|medium[- ]shot|over[- ]the[- ]shoulder|ots|pov|rule of thirds|lens|\d{2,3}\s*mm|symmetrical|dead[- ]on)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitCameraPositionRegex();

    [GeneratedRegex(@"\b(?:dolly|truck|orbit|arc|crane|pan|tilt|zoom|whip[- ]pan|handheld|tracking|follow[- ]shot|push[- ]in|pull[- ]back|pull[- ]out|static|locked[- ]off|tripod|hard[- ]cut|jump[- ]cut|cut to|transition)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitCameraTransitionRegex();

    [GeneratedRegex(@"\b(?:hard[- ]cut|jump[- ]cut|smash[- ]cut|cut to|shot[- ]reverse[- ]shot)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitHardCutRegex();

    [GeneratedRegex(@"\b(?:static|locked[- ]off|stationary camera|still camera|fixed camera|architectural lock)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitStaticCameraRegex();

    [GeneratedRegex(@"(?:<d>|""[^""]{2,}""|\b(?:says?|speaks?|speaking|whispers?|shouts?|yells?|asks?|replies?|monologue|dialogue|narration|narrator|voice[- ]?over|sings?)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitSpeechRegex();

    [GeneratedRegex(@"\b(?:no\s+(?:speech|dialogue|voice|talking|sound)|silent|mute|without\s+(?:speech|dialogue|sound))\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExplicitSilenceRegex();

    public static bool HasExplicitCameraPosition(string? prompt) =>
        !string.IsNullOrWhiteSpace(prompt) && ExplicitCameraPositionRegex().IsMatch(prompt);

    public static bool HasExplicitCameraTransition(string? prompt) =>
        !string.IsNullOrWhiteSpace(prompt) && ExplicitCameraTransitionRegex().IsMatch(prompt);

    public static bool HasExplicitHardCut(string? prompt) =>
        !string.IsNullOrWhiteSpace(prompt) && ExplicitHardCutRegex().IsMatch(prompt);

    public static bool HasExplicitStaticCamera(string? prompt) =>
        !string.IsNullOrWhiteSpace(prompt) && ExplicitStaticCameraRegex().IsMatch(prompt);

    // A silent beat in one shot cannot cancel authored lines elsewhere.
    [GeneratedRegex(@"<d>\s*[^<\s][^<]*</d>", RegexOptions.IgnoreCase)]
    private static partial Regex TaggedDialogueRegex();

    public static bool HasExplicitSpeechRequest(string? prompt) =>
        !string.IsNullOrWhiteSpace(prompt) &&
        (TaggedDialogueRegex().IsMatch(prompt) ||
         (!ExplicitSilenceRegex().IsMatch(prompt) && ExplicitSpeechRegex().IsMatch(prompt)));

    public static string[] ExtractImages(IReadOnlyList<Stage3DReferenceImage>? refs, int maxCount = 4)
    {
        if (refs == null || refs.Count == 0) return [];
        return refs
            .Select(r => StripDataPrefix(r.Base64Data))
            .Where(s => !string.IsNullOrWhiteSpace(s) && s.Length < 8_000_000)
            .Take(maxCount)
            .ToArray()!;
    }

    public static string StripDataPrefix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var trimmed = raw.Trim();
        var comma = trimmed.IndexOf(',');
        return trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0
            ? trimmed[(comma + 1)..]
            : trimmed;
    }

    /// <summary>
    /// Extracts a clean JsonObject from 30B local LLM outputs (qwen4:35b-a3b / gemma4:31b),
    /// stripping accidental &lt;think&gt;...&lt;/think&gt; blocks or markdown fences.
    /// </summary>
    public static JsonObject? SanitizeAndParseJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Trim();

        // Strip <think>...</think> blocks if emitted by a Qwen reasoning template
        int thinkEnd = text.LastIndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        if (thinkEnd >= 0)
            text = text[(thinkEnd + 8)..].Trim();

        // Strip markdown ```json ... ``` fences
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNl = text.IndexOf('\n');
            if (firstNl >= 0) text = text[(firstNl + 1)..];
            int endFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (endFence >= 0) text = text[..endFence];
            text = text.Trim();
        }

        int openBrace = text.IndexOf('{');
        int closeBrace = text.LastIndexOf('}');
        if (openBrace >= 0 && closeBrace > openBrace)
            text = text[openBrace..(closeBrace + 1)];

        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    public static JsonNode? GetNodeCI(JsonObject obj, params string[] candidateNames)
    {
        foreach (var candidate in candidateNames)
        {
            if (obj.TryGetPropertyValue(candidate, out var exact) && exact != null)
                return exact;
            var ci = obj.FirstOrDefault(kv => string.Equals(kv.Key, candidate, StringComparison.OrdinalIgnoreCase));
            if (ci.Key != null && ci.Value != null)
                return ci.Value;
        }
        return null;
    }

    // Keep the full script in prompt and in persisted state, but send it only once.
    public static Stage3DCreativeBrief? BriefForRequest(SceneStage3DState state) =>
        state.CreativeBrief is { } brief && brief.StoryIntention == state.Input.Prompt.Trim()
            ? brief with { StoryIntention = "Use the full script in prompt." }
            : state.CreativeBrief;

    public static JsonObject? DraftForRequest(SceneStage3DState state)
    {
        if (state.DraftDocument is not { ValueKind: JsonValueKind.Object }) return null;
        var draft = CloneDraftOrDefault(state);
        if (draft["originalPrompt"] is JsonValue value && value.TryGetValue<string>(out var original)
            && original == state.Input.Prompt)
            draft.Remove("originalPrompt");
        return draft;
    }

    // Include model load, prompt evaluation, image encoding and generation. Leave
    // headroom under the 10-minute director-to-specialist mailbox deadline.
    internal static int PlanningSeconds(int characters, int images) =>
        Math.Clamp(180 + 15 * (characters / 1000) + 45 * images, 180, 480);

    public static async Task<JsonObject?> ChatJsonAsync(
        IHttpClientFactory clients,
        string model,
        string systemPrompt,
        string userPrompt,
        string[]? base64Images,
        CancellationToken ct,
        int? timeoutSeconds = null,
        object? formatSchema = null,
        bool longBlockingPlan = false)
    {
        var seconds = timeoutSeconds ?? PlanningSeconds(userPrompt.Length, base64Images?.Length ?? 0);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = deadline.Token;

        var effectiveModel = base64Images is { Length: > 0 }
            ? (string.IsNullOrWhiteSpace(OllamaRuntimeConfiguration.GetVisionModel()) ? model : OllamaRuntimeConfiguration.GetVisionModel())
            : model;
        if (string.IsNullOrWhiteSpace(effectiveModel))
            effectiveModel = OllamaRuntimeConfiguration.GetDefaultModel();

        object userMsg = base64Images is { Length: > 0 }
            ? new { role = "user", content = userPrompt, images = base64Images }
            : new { role = "user", content = userPrompt };

        using var http = clients.CreateClient("SceneVideoPlanner");
        var url = OllamaRuntimeConfiguration.GetApiUrlWithTrailingSlash() + "api/chat";
        var request = new Dictionary<string, object>
        {
            ["model"] = effectiveModel,
            ["stream"] = false,
            ["think"] = false,
            ["format"] = formatSchema ?? "json",
            ["messages"] = new object[] { new { role = "system", content = systemPrompt }, userMsg },
            ["options"] = new { temperature = 0.15, num_ctx = longBlockingPlan ? 24576 : 16384,
                num_predict = longBlockingPlan ? 8192 : 4096 }
        };

        try
        {
            while (true)
            {
                using var res = await http.PostAsJsonAsync(url, request, token);
                if (!res.IsSuccessStatusCode)
                {
                    var error = Stage3DStepFailure.ExtractJsonError(await res.Content.ReadAsStringAsync(token));
                    // Some model templates reject even think=false. Only retry an explicit
                    // rejection of that option, once, within the original time budget.
                    if (res.StatusCode == System.Net.HttpStatusCode.BadRequest &&
                        error.Contains("think", StringComparison.OrdinalIgnoreCase) &&
                        (error.Contains("support", StringComparison.OrdinalIgnoreCase) ||
                         error.Contains("unknown field", StringComparison.OrdinalIgnoreCase)) &&
                        request.Remove("think"))
                        continue;

                    var detail = string.IsNullOrWhiteSpace(error) ? res.ReasonPhrase :
                        error.Length > 320 ? error[..320] + "…" : error;
                    throw new HttpRequestException($"Ollama ({effectiveModel}) returned HTTP {(int)res.StatusCode}: {detail}",
                        null, res.StatusCode);
                }

                var body = await res.Content.ReadFromJsonAsync<JsonElement>(WebJson, token);
                var content = body.GetProperty("message").GetProperty("content").GetString();
                var parsed = SanitizeAndParseJsonObject(content);
                if (parsed == null && body.TryGetProperty("done_reason", out var reason) && reason.GetString() == "length")
                    throw new JsonException("Ollama reached the output limit before completing the 3D plan. Use shorter action descriptions or split the sequence.");
                return parsed;
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException($"Ollama ({effectiveModel}) timed out after {seconds} seconds. Check the model load or select a faster model in Settings.", ex);
        }
    }

    public static JsonObject CloneDraftOrDefault(SceneStage3DState state)
    {
        if (state.DraftDocument is { ValueKind: JsonValueKind.Object } el)
        {
            if (JsonNode.Parse(el.GetRawText()) is JsonObject parsed)
                return parsed;
        }
        return new JsonObject
        {
            ["title"] = string.IsNullOrWhiteSpace(state.StoryName) ? "3D Stage" : state.StoryName,
            ["originalPrompt"] = state.Input.Prompt,
            ["durationSec"] = ResolvedDurationSec(state),
            ["autoDuration"] = !HasResolvedDuration(state) && state.Input.AutoDuration,
            ["aspectRatio"] = string.IsNullOrWhiteSpace(state.Input.AspectRatio) ? "16:9" : state.Input.AspectRatio
        };
    }

    /// <summary>True when the run has an explicit duration or the prompt states a film length (e.g. 30s in 3×10s shots).</summary>
    public static bool HasResolvedDuration(SceneStage3DState state) =>
        state.Input.DurationSeconds is > 0 || SceneShotDuration.ResolveFilm(state.Input.Prompt) is > 0;

    public static double ResolvedDurationSec(SceneStage3DState state) =>
        state.Input.DurationSeconds is > 0
            ? state.Input.DurationSeconds.Value
            : SceneShotDuration.ResolveFilm(state.Input.Prompt) ?? 10.0;

    /// <summary>JSON null / missing durationSec is a JsonNode null, not 0 — never call GetValue&lt;double&gt; on it.</summary>
    public static double ReadNum(JsonNode? node, double fallback)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return l;
        }
        return fallback;
    }

    /// <summary>Keep specialist drafts on the prompt/metadata film length instead of the 10s default.</summary>
    public static JsonElement StampResolvedDuration(SceneStage3DState state)
    {
        if (!HasResolvedDuration(state) || state.DraftDocument is not { ValueKind: JsonValueKind.Object })
            return state.DraftDocument ?? default;
        var draft = CloneDraftOrDefault(state);
        draft["durationSec"] = ResolvedDurationSec(state);
        draft["autoDuration"] = false;
        return JsonSerializer.Deserialize<JsonElement>(draft.ToJsonString(), WebJson);
    }

    public static Stage3DCreativeBrief BuildOrUpdateCreativeBrief(
        SceneStage3DState state,
        JsonObject? llmBrief = null)
    {
        var prompt = (state.Input.Prompt ?? "").Trim();
        double dur = ResolvedDurationSec(state);
        bool hasLayoutRef = state.Input.ReferenceImages?.Any(r => string.Equals(r.Role, "Layout", StringComparison.OrdinalIgnoreCase)) == true;

        bool camPosInferred = !HasExplicitCameraPosition(prompt) && !hasLayoutRef;
        bool camTransInferred = !HasExplicitCameraTransition(prompt);
        bool hasSpeech = HasExplicitSpeechRequest(prompt);
        bool soundInferred = !hasSpeech && !ExplicitSilenceRegex().IsMatch(prompt);

        string ReadBriefField(string key, string fallback)
        {
            if (llmBrief != null && GetNodeCI(llmBrief, key)?.GetValue<string>() is { Length: > 2 } s)
                return s.Trim();
            return fallback;
        }

        var defaultStartCam = hasLayoutRef
            ? "ArchitecturalLock symmetrical room framing matching the attached layout reference."
            : camPosInferred
                ? "Inferred SubjectTrack start on the Z-axis (DollyIn azimuthOffsetDeg≈0, or Follow with |azimuth|<=18). Eye-level/heroic close-ups stay under 16° pitch. Keep any projection wall AgainstWall North in frame."
                : "Honor the creator's requested camera angle and framing directly.";

        var defaultTrans = camTransInferred
                ? (dur >= 6.5
                ? "Inferred ContinuityIn='Blend' on every shot after the first (transitionDurationSec >= 1.4). Keep azimuthOffsetDeg within 42° of the previous shot so the camera cannot jump 20m between shots. Shot 1 Follow/WS SubjectTrack, shot 2 Blend into MCU still SubjectTrack."
                : "Inferred SubjectTrack Follow (or gentle DollyIn) so the subject stays framed; no hard jump cuts.")
            : "Honor the creator's requested camera movement and transition timing.";

        var defaultSound = hasSpeech
            ? "dialogue_present: Preserve requested spoken dialogue timing and natural lip/gesture phrasing."
            : "silent_with_3d_foley: No spoken dialogue requested — keep character mouths closed during AI Video generation and derive grounded ambient + action-hit foley cues from 3D blocking.";

        return new Stage3DCreativeBrief(
            StoryIntention: ReadBriefField("storyIntention", string.IsNullOrWhiteSpace(prompt) ? "Cinematic 3D previsualization for AI Video generation." : prompt),
            AiVideoConditioningGoal: ReadBriefField("aiVideoConditioningGoal",
                "Produce crisp 3D silhouettes, clear foreground/midground/background depth separation, accurate tabletop surface contacts, and smooth non-jarring camera parallax so the AI Video generator accurately mimics the 3D animation."),
            GapFilledSetAndProps: ReadBriefField("gapFilledSetAndProps",
                "Fill any unspecified architectural openings (window key light / entrance doorway) and context-appropriate Tier 1 furniture or multi-part Kitbash props while keeping actor walk lanes unobstructed."),
            GapFilledPerformanceArc: ReadBriefField("gapFilledPerformanceArc",
                "Choreograph a complete, motivated performance arc (purposeful entrance/approach -> prop or furniture interaction / expressive gesture -> settled closing hold) instead of static poses."),
            StartingCameraPlan: ReadBriefField("startingCameraPlan", defaultStartCam),
            CameraTransitionPlan: ReadBriefField("cameraTransitionPlan", defaultTrans),
            SoundAndDialoguePolicy: TaggedDialogueRegex().IsMatch(prompt)
                ? "dialogue_present: Keep tagged lines at their scripted times. Respect shot-specific silence and facial constraints."
                : ReadBriefField("soundAndDialoguePolicy", defaultSound),
            CameraPositionWasInferred: camPosInferred,
            CameraTransitionWasInferred: camTransInferred,
            SoundWasInferred: soundInferred);
    }
}

public sealed class OllamaStage3DSetArchitect(IHttpClientFactory clients) : IStage3DSetArchitect
{
    private const string SystemPrompt = """
        You are the Set & Asset Architect in AGCTOR's 3D Stage Graph (scene-stage-3d), optimized for local 30B models (qwen4:35b-a3b / gemma4:31b).
        FINAL GOAL: Your 3D models and architectural set will render conditioning passes (clay, depth, keyframes) and choreography instructions for an AI Video generator!
        Therefore:
        1. INTERPRET & FILL GAPS: If the creator's prompt is short or incomplete (e.g. missing room details, lighting windows, or supporting furniture/props), fill in realistic, story-appropriate 3D furniture, tabletop props, and wall openings (Window for natural key light, Doorway for entrances) that create rich foreground/midground/background depth for AI Video generation.
        2. HIGH-QUALITY 3D MODELS:
           - Supported shapes: Mannequin, Quadruped, Bird, Table, Desk, Chair, Sofa, Armchair, Bed, Counter, KitchenIsland, Bookshelf, Appliance, Doorway, Window, Stairs, Mug, Bottle, Bowl, Laptop, Screen, Lamp, Plant, Car, Pillar, Tree, Kitbash, Box, Cylinder, Sphere.
           - Whenever the story mentions a distinctive or novel object not in the standard list (e.g. sword, pedestal, lantern, treasure chest, camera rig, altar, telescope, fountain), set "shape": "Kitbash" and build a multi-part 3D assembly in "asset": { "sourceKind": "ParametricKitbash", "kitbashParts": [ { "name": "base", "primitive": "Box|Cylinder|Sphere|TaperedCylinder", "localCenter": {"x":0,"y":0.2,"z":0}, "size": {"x":0.5,"y":0.4,"z":0.5} }, ... ] } (2 to 5 parts with realistic meter proportions).
        3. SCENE MEMORY DISCIPLINE: Reuse provided Scene Memory entity IDs verbatim. Never inject unrelated catalog characters not called for by this prompt.
        Return ONLY valid JSON:
        {
          "title": string,
          "durationSec": number,
          "creativeBrief": {
            "storyIntention": string,
            "gapFilledSetAndProps": string,
            "gapFilledPerformanceArc": string,
            "startingCameraPlan": string,
            "cameraTransitionPlan": string
          },
          "set": {
            "name": string,
            "environmentType": "InteriorRoom|ExteriorStreet|Corridor|OpenStage",
            "width": number,
            "depth": number,
            "height": number,
            "atmosphere": string,
            "openings": [ { "kind": "Window|Doorway|Archway", "wall": "North|South|East|West", "offsetMeters": number, "widthMeters": number, "heightMeters": number, "sillHeightMeters": number } ]
          },
          "entities": [
            { "id": string, "name": string, "kind": "Character|Animal|Bird|Furniture|Prop|Vehicle|Landmark", "shape": string, "scale": {"x":number,"y":number,"z":number}, "asset": object|null }
          ]
        }
        """;

    public async Task<JsonElement> DesignSetAndAssetsAsync(
        SceneWorkspace workspace,
        IReadOnlyList<SceneSetBlueprint> existingBlueprints,
        IReadOnlyList<SceneEntitySpatialProfile> existingProfiles,
        SceneStage3DState state,
        CancellationToken ct)
    {
        state.CreativeBrief ??= Stage3DOllamaHelper.BuildOrUpdateCreativeBrief(state);
        var draft = Stage3DOllamaHelper.CloneDraftOrDefault(state);
        var images = Stage3DOllamaHelper.ExtractImages(state.Input.ReferenceImages);
        var context = JsonSerializer.Serialize(new
        {
            prompt = state.Input.Prompt,
            attempt = state.Attempt,
            guidance = state.GuidanceNote,
            directorCreativeBrief = Stage3DOllamaHelper.BriefForRequest(state),
            criticFeedbackToFix = state.LatestCritique?.ConcreteFixes ?? state.LatestCritique?.Issues,
            directorRepairOrder = state.PendingRepairs,
            currentDraft = Stage3DOllamaHelper.DraftForRequest(state),
            sceneMemoryEntities = workspace.Entities.Select(e => new { e.Id, e.Name, e.Kind }),
            savedSetBlueprints = existingBlueprints,
            savedEntityProfiles = existingProfiles,
            referenceImageRoles = state.Input.ReferenceImages?.Select((r, i) => new { index = i + 1, r.Name, r.Role })
        }, Stage3DOllamaHelper.WebJson);

        // An empty model response is not a design. Let the Director retry the
        // failed step instead of compiling a generic set or reusing an old draft.
        var reply = await Stage3DOllamaHelper.ChatJsonAsync(clients, state.Model, SystemPrompt, context, images, ct)
            ?? throw new JsonException("The 3D architect returned invalid JSON. Check the selected Ollama model.");
        if (Stage3DOllamaHelper.GetNodeCI(reply, "entities", "objects", "assets", "actors") is not JsonArray entArr ||
            !entArr.OfType<JsonObject>().Any(e => Stage3DOllamaHelper.GetNodeCI(e, "name", "id") is JsonValue v &&
                v.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name)))
            throw new JsonException("The 3D architect returned no usable objects. Check the selected Ollama model.");

        if (Stage3DOllamaHelper.GetNodeCI(reply, "creativeBrief", "brief") is JsonObject briefObj)
            state.CreativeBrief = Stage3DOllamaHelper.BuildOrUpdateCreativeBrief(state, briefObj);
        if (Stage3DOllamaHelper.GetNodeCI(reply, "title") is { } titleNode)
            draft["title"] = titleNode.DeepClone();
        if (Stage3DOllamaHelper.GetNodeCI(reply, "durationSec", "duration") is JsonValue durNode &&
            (durNode.TryGetValue<double>(out _) || durNode.TryGetValue<int>(out _) || durNode.TryGetValue<long>(out _)))
            draft["durationSec"] = durNode.DeepClone();
        if (Stage3DOllamaHelper.GetNodeCI(reply, "set", "room", "environment") is JsonObject setObj)
            draft["set"] = setObj.DeepClone();
        draft["entities"] = MergeEntitiesPreservingSpatial(draft["entities"] as JsonArray, entArr);
        EnsureRichSetAndEntitiesForIncompletePrompt(draft, existingBlueprints, state);
        return JsonSerializer.Deserialize<JsonElement>(draft.ToJsonString(), Stage3DOllamaHelper.WebJson);
    }

    private static bool MentionsTree(string text) =>
        Regex.IsMatch(text, @"\btrees?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static JsonArray MergeEntitiesPreservingSpatial(JsonArray? existing, JsonArray incoming)
    {
        var byId = (existing ?? []).OfType<JsonObject>()
            .Where(o => Stage3DOllamaHelper.GetNodeCI(o, "id")?.GetValue<string>() is { Length: > 0 })
            .ToDictionary(o => Stage3DOllamaHelper.GetNodeCI(o, "id")!.GetValue<string>(), o => o, StringComparer.OrdinalIgnoreCase);

        var merged = new JsonArray();
        int idx = 1;
        foreach (var node in incoming.OfType<JsonObject>())
        {
            var clone = new JsonObject();
            var id = Stage3DOllamaHelper.GetNodeCI(node, "id")?.GetValue<string>() ?? $"ent_{idx}";
            var name = Stage3DOllamaHelper.GetNodeCI(node, "name")?.GetValue<string>() ?? id;
            var kind = NormalizeEntityKind(Stage3DOllamaHelper.GetNodeCI(node, "kind", "type")?.GetValue<string>(), name);
            var shape = NormalizeShape(Stage3DOllamaHelper.GetNodeCI(node, "shape", "archetype")?.GetValue<string>(), name, kind);

            clone["id"] = id;
            clone["name"] = name;
            clone["kind"] = kind;
            clone["shape"] = shape;
            if (Stage3DOllamaHelper.GetNodeCI(node, "scale", "size") is JsonObject sc)
                clone["scale"] = sc.DeepClone();
            if (Stage3DOllamaHelper.GetNodeCI(node, "asset") is JsonObject asset)
            {
                clone["asset"] = asset.DeepClone();
                if (kind == "Character" && asset["kitbashParts"] is JsonArray { Count: > 0 })
                    clone["shape"] = "Kitbash";
            }
            if (kind == "Bird") clone["shape"] = "Bird";
            if (Stage3DOllamaHelper.GetNodeCI(node, "spatial") is JsonObject sp)
                clone["spatial"] = sp.DeepClone();
            if (Stage3DOllamaHelper.GetNodeCI(node, "placementHint") is { } ph)
                clone["placementHint"] = ph.DeepClone();
            if (Stage3DOllamaHelper.GetNodeCI(node, "initialPosition") is JsonObject ip)
                clone["initialPosition"] = ip.DeepClone();
            if (Stage3DOllamaHelper.GetNodeCI(node, "initialSurfaceEntityId") is { } isurf)
                clone["initialSurfaceEntityId"] = isurf.DeepClone();

            if (byId.TryGetValue(id, out var prev))
            {
                if (clone["spatial"] == null && prev["spatial"] != null) clone["spatial"] = prev["spatial"]!.DeepClone();
                if (clone["initialPosition"] == null && prev["initialPosition"] != null) clone["initialPosition"] = prev["initialPosition"]!.DeepClone();
                if (clone["initialSurfaceEntityId"] == null && prev["initialSurfaceEntityId"] != null) clone["initialSurfaceEntityId"] = prev["initialSurfaceEntityId"]!.DeepClone();
            }
            merged.Add(clone);
            idx++;
        }
        return merged;
    }

    private static void EnsureRichSetAndEntitiesForIncompletePrompt(
        JsonObject draft,
        IReadOnlyList<SceneSetBlueprint> blueprints,
        SceneStage3DState state)
    {
        var p = state.Input.Prompt ?? "";
        var lower = p.ToLowerInvariant();
        if (draft["set"] is not JsonObject setObj)
        {
            if (blueprints.Count > 0)
            {
                var bp = blueprints[0];
                setObj = (JsonObject)JsonNode.Parse(JsonSerializer.Serialize(new
                {
                    locationEntityId = bp.LocationEntityId,
                    name = bp.Name,
                    environmentType = bp.EnvironmentType,
                    width = bp.WidthMeters,
                    depth = bp.DepthMeters,
                    height = bp.HeightMeters,
                    atmosphere = bp.Atmosphere,
                    openings = bp.Openings
                }, Stage3DOllamaHelper.WebJson))!;
            }
            else
            {
                bool outdoor = lower.Contains("street") || lower.Contains("park") || lower.Contains("outside") ||
                               lower.Contains("forest") || lower.Contains("courtyard") || lower.Contains("beach");
                setObj = new JsonObject
                {
                    ["name"] = outdoor ? "Exterior Set" : "Studio Room",
                    ["environmentType"] = outdoor ? "ExteriorStreet" : "InteriorRoom",
                    ["width"] = outdoor ? 14.0 : 5.8,
                    ["depth"] = outdoor ? 14.0 : 6.2,
                    ["height"] = 3.2,
                    ["atmosphere"] = "cinematic"
                };
            }
            draft["set"] = setObj;
        }

        // Ensure InteriorRoom has motivated lighting/entrance openings if LLM omitted them
        var envType = setObj["environmentType"]?.GetValue<string>() ?? "InteriorRoom";
        if (string.Equals(envType, "InteriorRoom", StringComparison.OrdinalIgnoreCase) &&
            (setObj["openings"] is not JsonArray opArr || opArr.Count == 0))
        {
            var openings = new JsonArray
            {
                new JsonObject
                {
                    ["kind"] = "Window",
                    ["wall"] = "West",
                    ["offsetMeters"] = -0.3,
                    ["widthMeters"] = 1.5,
                    ["heightMeters"] = 1.4,
                    ["sillHeightMeters"] = 0.95
                }
            };
            if (lower.Contains("enter") || lower.Contains("walk in") || lower.Contains("door"))
            {
                openings.Add(new JsonObject
                {
                    ["kind"] = "Doorway",
                    ["wall"] = "East",
                    ["offsetMeters"] = 0.6,
                    ["widthMeters"] = 1.0,
                    ["heightMeters"] = 2.15,
                    ["sillHeightMeters"] = 0.0
                });
            }
            setObj["openings"] = openings;
        }

        var entities = draft["entities"] as JsonArray ?? new JsonArray();
        // Gap-fill supporting 3D furniture & props if the scene only has a bare character
        bool hasSetPieces = entities.OfType<JsonObject>().Any(e =>
            e["kind"]?.GetValue<string>() is "Furniture" or "Landmark" or "Prop" or "Vehicle");
        if (!hasSetPieces)
        {
            if (lower.Contains("office") || lower.Contains("detective") || lower.Contains("desk") || lower.Contains("study"))
            {
                entities.Add(new JsonObject { ["id"] = "desk_1", ["name"] = "Writing Desk", ["kind"] = "Furniture", ["shape"] = "Desk" });
                entities.Add(new JsonObject { ["id"] = "chair_1", ["name"] = "Desk Chair", ["kind"] = "Furniture", ["shape"] = "Chair" });
                entities.Add(new JsonObject { ["id"] = "lamp_1", ["name"] = "Desk Lamp", ["kind"] = "Prop", ["shape"] = "Lamp" });
                entities.Add(new JsonObject { ["id"] = "laptop_1", ["name"] = "Laptop", ["kind"] = "Prop", ["shape"] = "Laptop" });
            }
            else if (lower.Contains("temple") || lower.Contains("altar") || lower.Contains("sword") || lower.Contains("relic"))
            {
                entities.Add(new JsonObject { ["id"] = "pillar_1", ["name"] = "Stone Pillar", ["kind"] = "Landmark", ["shape"] = "Pillar" });
                entities.Add(new JsonObject
                {
                    ["id"] = "altar_1",
                    ["name"] = "Stone Pedestal Altar",
                    ["kind"] = "Furniture",
                    ["shape"] = "Kitbash",
                    ["scale"] = new JsonObject { ["x"] = 0.9, ["y"] = 1.05, ["z"] = 0.9 },
                    ["asset"] = new JsonObject
                    {
                        ["sourceKind"] = "ParametricKitbash",
                        ["kitbashParts"] = new JsonArray
                        {
                            new JsonObject { ["name"] = "plinth", ["primitive"] = "Box", ["localCenter"] = new JsonObject { ["x"] = 0, ["y"] = 0.15, ["z"] = 0 }, ["size"] = new JsonObject { ["x"] = 0.9, ["y"] = 0.3, ["z"] = 0.9 } },
                            new JsonObject { ["name"] = "column", ["primitive"] = "TaperedCylinder", ["localCenter"] = new JsonObject { ["x"] = 0, ["y"] = 0.55, ["z"] = 0 }, ["size"] = new JsonObject { ["x"] = 0.55, ["y"] = 0.5, ["z"] = 0.55 } },
                            new JsonObject { ["name"] = "artifact", ["primitive"] = "Sphere", ["localCenter"] = new JsonObject { ["x"] = 0, ["y"] = 0.95, ["z"] = 0 }, ["size"] = new JsonObject { ["x"] = 0.28, ["y"] = 0.28, ["z"] = 0.28 } }
                        }
                    }
                });
            }
            else if (string.Equals(envType, "InteriorRoom", StringComparison.OrdinalIgnoreCase))
            {
                bool sofaRoom = lower.Contains("living") || lower.Contains("sofa") || lower.Contains("couch") || lower.Contains("lounge");
                entities.Add(new JsonObject
                {
                    ["id"] = sofaRoom ? "sofa_1" : "table_1",
                    ["name"] = sofaRoom ? "Lounge Sofa" : "Table",
                    ["kind"] = "Furniture",
                    ["shape"] = sofaRoom ? "Sofa" : "Table"
                });
                if (!sofaRoom)
                {
                    entities.Add(new JsonObject { ["id"] = "chair_1", ["name"] = "Chair", ["kind"] = "Furniture", ["shape"] = "Chair" });
                    entities.Add(new JsonObject { ["id"] = "mug_1", ["name"] = "Ceramic Mug", ["kind"] = "Prop", ["shape"] = "Mug" });
                }
                else
                {
                    entities.Add(new JsonObject { ["id"] = "plant_1", ["name"] = "Floor Plant", ["kind"] = "Prop", ["shape"] = "Plant" });
                }
            }
            else
            {
                bool natural = Regex.IsMatch(lower, @"\b(forest|park)\b") || MentionsTree(lower);
                entities.Add(new JsonObject
                {
                    ["id"] = "landmark_1",
                    ["name"] = natural ? "Tree" : "Street Lamp Pillar",
                    ["kind"] = "Landmark",
                    ["shape"] = natural ? "Tree" : "Pillar"
                });
            }
        }

        draft["entities"] = entities;
    }

    private static string NormalizeEntityKind(string? raw, string name)
    {
        var l = (raw ?? "").Trim().ToLowerInvariant();
        if (l.Contains("char") || l.Contains("human") || l.Contains("person") || l.Contains("actor")) return "Character";
        if (l.Contains("animal") || l.Contains("dog") || l.Contains("cat") || l.Contains("horse")) return "Animal";
        if (l.Contains("bird")) return "Bird";
        if (l.Contains("veh") || l.Contains("car")) return "Vehicle";
        if (l.Contains("furn")) return "Furniture";
        if (l.Contains("land") || l.Contains("arch")) return "Landmark";
        if (l.Contains("prop") || l.Contains("obj")) return "Prop";

        var nl = name.ToLowerInvariant();
        if (nl.Contains("table") || nl.Contains("desk") || nl.Contains("chair") || nl.Contains("sofa") || nl.Contains("couch") || nl.Contains("bed") || nl.Contains("counter") || nl.Contains("shelf"))
            return "Furniture";
        if (MentionsTree(nl) || nl.Contains("pillar") || nl.Contains("door"))
            return "Landmark";
        return "Prop";
    }

    private static string NormalizeShape(string? raw, string name, string kind)
    {
        string[] valid =
        [
            "Mannequin", "Quadruped", "Bird", "Table", "Desk", "Chair", "Sofa", "Armchair", "Bed",
            "Counter", "KitchenIsland", "Bookshelf", "Appliance", "Doorway", "Window", "Stairs",
            "Mug", "Bottle", "Bowl", "Laptop", "Screen", "Lamp", "Plant", "Car", "Pillar", "Tree",
            "Kitbash", "Box", "Cylinder", "Sphere"
        ];
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var match = valid.FirstOrDefault(v => string.Equals(v, raw.Trim().Replace("_", "").Replace("-", ""), StringComparison.OrdinalIgnoreCase));
            if (match != null) return match;
        }
        if (kind == "Character") return "Mannequin";
        if (kind == "Animal") return "Quadruped";
        if (kind == "Bird") return "Bird";

        var l = name.ToLowerInvariant();
        if (l.Contains("mug") || l.Contains("cup") || l.Contains("coffee")) return "Mug";
        if (l.Contains("bottle")) return "Bottle";
        if (l.Contains("bowl") || l.Contains("plate")) return "Bowl";
        if (l.Contains("laptop") || l.Contains("notebook")) return "Laptop";
        if (l.Contains("screen") || l.Contains("monitor") || l.Contains("tv")) return "Screen";
        if (l.Contains("lamp") || l.Contains("lantern")) return "Lamp";
        if (l.Contains("plant") || l.Contains("flower")) return "Plant";
        if (l.Contains("armchair")) return "Armchair";
        if (l.Contains("chair") || l.Contains("stool")) return "Chair";
        if (l.Contains("sofa") || l.Contains("couch")) return "Sofa";
        if (l.Contains("bed")) return "Bed";
        if (l.Contains("desk")) return "Desk";
        if (l.Contains("island")) return "KitchenIsland";
        if (l.Contains("counter") || l.Contains("bar")) return "Counter";
        if (l.Contains("shelf") || l.Contains("bookcase")) return "Bookshelf";
        if (l.Contains("table")) return "Table";
        if (l.Contains("car") || l.Contains("vehicle")) return "Car";
        if (MentionsTree(l)) return "Tree";
        if (l.Contains("pillar") || l.Contains("column")) return "Pillar";
        if (l.Contains("door")) return "Doorway";
        if (l.Contains("window")) return "Window";
        if (l.Contains("stair")) return "Stairs";
        return "Box";
    }
}

public sealed class OllamaStage3DSpatialBlocker(IHttpClientFactory clients) : IStage3DSpatialBlocker
{
    private const string SystemPrompt = """
        You are the Spatial Blocking Agent in AGCTOR's 3D Stage Graph (scene-stage-3d), optimized for local 30B models (qwen4:35b-a3b / gemma4:31b).
        FINAL GOAL: Place every 3D object with physical accuracy and choreograph compelling, natural character animation ("actionClips") so an AI Video generator can follow the 3D render accurately.
        RULES:
        1. TABLETOP CONTACTS: NEVER leave mugs, laptops, lamps, bowls, or bottles on the floor — attach them with "spatial": { "relation": "OnSurface", "anchorEntityId": "<table_or_desk_id>", "surfaceU": 0.0, "surfaceV": 0.2 } and "initialSurfaceEntityId": "<table_or_desk_id>".
        2. ROOM LAYOUT: Place wall furniture with "spatial": { "relation": "AgainstWall", "wall": "North|South|East|West", "alongWallNormalized": 0.0, "wallGapMeters": 0.25 } and companion seating with "spatial": { "relation": "Beside", "anchorEntityId": "<table_id>", "side": "Left|Right|Front|Back", "distanceMeters": 0.16, "facingEntityId": "<table_id>" }. Projection walls / cinema screens go AgainstWall North (NOT OnSurface on a desk) at ~2.8m wide so a Z-axis dolly keeps them in frame.
        3. FILL INCOMPLETE ANIMATION GAPS: If the creator's prompt gives incomplete movement details, choreograph an impressive multi-beat performance across [0, durationSec] (e.g. purposeful WalkTo/SneakTo entrance -> PickUp/PlaceOn/Sit/Gesture interaction -> expressive closing hold) with clear unobstructed sightlines to the camera.
        4. VIEWPORT ANNOTATIONS: Honor any supplied 3D viewport pins/arrows via "placementHint": "explicit" + "initialPosition" or actionClip "targetPosition".
        5. Preserve small performers: position a perched bird explicitly at its support height. Give each landing a separate targetPosition in metres at the actual perch and targetEntityId of the supporting actor. Keep nearby hops short.
        Keep promptSpan brief. Omit unused optional fields instead of repeating nulls. Include every timed shot.
        Supported actions: Idle, WalkTo, SneakTo, RunTo, JumpTo, FlyTo, GlideTo, DriveTo, TurnToward, Sit, PickUp, PlaceOn, Gesture, Reach, Fall.
        Return ONLY valid JSON:
        {
          "entities": [ { "id": string, "placementHint": string, "initialPosition": {"x":number,"y":number,"z":number}|null, "initialRotationY": number, "initialHolderEntityId": string|null, "initialSurfaceEntityId": string|null, "spatial": { "relation": "AgainstWall|OnSurface|Beside|AtRoomNormalized|CenterOfRoom", "wall": string|null, "anchorEntityId": string|null, "side": string|null, "distanceMeters": number, "surfaceU": number, "surfaceV": number } } ],
          "actionClips": [ { "entityId": string, "startSec": number, "endSec": number, "promptSpan": string, "action": string, "targetEntityId": string|null, "targetPosition": {"x":number,"y":number,"z":number}|null, "heldObjectId": string|null, "destinationSurfaceId": string|null } ]
        }
        """;

    public async Task<JsonElement> PlanBlockingAndActionsAsync(
        SceneWorkspace workspace,
        IReadOnlyList<SceneShotStaging> priorStagings,
        SceneStage3DState state,
        CancellationToken ct)
    {
        state.CreativeBrief ??= Stage3DOllamaHelper.BuildOrUpdateCreativeBrief(state);
        var draft = Stage3DOllamaHelper.CloneDraftOrDefault(state);
        var images = Stage3DOllamaHelper.ExtractImages(state.Input.ReferenceImages);
        var priorEnd = priorStagings.LastOrDefault();

        var context = JsonSerializer.Serialize(new
        {
            prompt = state.Input.Prompt,
            durationSec = draft["durationSec"],
            attempt = state.Attempt,
            guidance = state.GuidanceNote,
            directorCreativeBrief = Stage3DOllamaHelper.BriefForRequest(state),
            annotations = state.Input.Annotations,
            criticIssuesToFix = state.LatestCritique?.ConcreteFixes ?? state.LatestCritique?.Issues,
            directorRepairOrder = state.PendingRepairs,
            set = draft["set"],
            entities = draft["entities"],
            priorShotEndingTransforms = priorEnd?.EntityTransforms
        }, Stage3DOllamaHelper.WebJson);

        var reply = await Stage3DOllamaHelper.ChatJsonAsync(clients, state.Model, SystemPrompt, context, images, ct,
            longBlockingPlan: state.Input.Prompt?.Length >= 8000 || Stage3DOllamaHelper.ResolvedDurationSec(state) >= 40)
            ?? throw new JsonException("The 3D blocking agent returned invalid JSON.");
        if (Stage3DOllamaHelper.GetNodeCI(reply, "entities", "placements", "objects") is JsonArray incomingPlacements &&
            draft["entities"] is JsonArray existingEntities)
            ApplyPlacementUpdates(existingEntities, incomingPlacements);
        if (Stage3DOllamaHelper.GetNodeCI(reply, "actionClips", "actions", "animations", "choreography") is JsonArray clips && clips.Count > 0)
            draft["actionClips"] = clips.DeepClone();
        else if (Regex.IsMatch(state.Input.Prompt ?? "", @"(?im)^\s*(?:shot|clip)\s+\d+\b") &&
                 draft["entities"] is JsonArray actors && actors.OfType<JsonObject>().Any(e => e["kind"]?.GetValue<string>() is "Character" or "Animal" or "Bird"))
            throw new JsonException("The blocking agent omitted the scripted actions. Retry the shot plan.");

        EnsureRelationalDefaults(draft, state.Input.Prompt);
        return JsonSerializer.Deserialize<JsonElement>(draft.ToJsonString(), Stage3DOllamaHelper.WebJson);
    }

    private static void ApplyPlacementUpdates(JsonArray existingEntities, JsonArray incomingPlacements)
    {
        var byId = incomingPlacements.OfType<JsonObject>()
            .Where(o => Stage3DOllamaHelper.GetNodeCI(o, "id")?.GetValue<string>() is { Length: > 0 })
            .ToDictionary(o => Stage3DOllamaHelper.GetNodeCI(o, "id")!.GetValue<string>(), o => o, StringComparer.OrdinalIgnoreCase);

        foreach (var ent in existingEntities.OfType<JsonObject>())
        {
            var id = ent["id"]?.GetValue<string>();
            if (id == null || !byId.TryGetValue(id, out var patch)) continue;
            foreach (var key in new[] { "placementHint", "initialPosition", "initialRotationY", "initialHolderEntityId", "initialSurfaceEntityId", "spatial" })
            {
                if (Stage3DOllamaHelper.GetNodeCI(patch, key) is { } val)
                    ent[key] = val.DeepClone();
            }
        }
    }

    private static void EnsureRelationalDefaults(JsonObject draft, string? rawPrompt)
    {
        if (draft["entities"] is not JsonArray entities) return;
        string? primaryTableId = null;
        string? focalFurnitureId = null;

        foreach (var ent in entities.OfType<JsonObject>())
        {
            var shape = ent["shape"]?.GetValue<string>() ?? "";
            var kind = ent["kind"]?.GetValue<string>() ?? "";
            var name = ent["name"]?.GetValue<string>() ?? ent["id"]?.GetValue<string>() ?? "";
            bool projectionWall = name.Contains("projection", StringComparison.OrdinalIgnoreCase)
                || (shape.Equals("Screen", StringComparison.OrdinalIgnoreCase)
                    && (kind is "Furniture" or "Landmark"
                        || name.Contains("wall", StringComparison.OrdinalIgnoreCase)));
            if (projectionWall)
            {
                if (kind == "Prop") ent["kind"] = "Furniture";
                ent["initialSurfaceEntityId"] = null;
                ent["spatial"] = new JsonObject
                {
                    ["relation"] = "AgainstWall",
                    ["wall"] = "North",
                    ["alongWallNormalized"] = 0.0,
                    ["wallGapMeters"] = 0.12
                };
                continue;
            }
            if (shape is "Table" or "Desk" or "Counter" or "KitchenIsland")
            {
                primaryTableId ??= ent["id"]?.GetValue<string>();
                focalFurnitureId ??= primaryTableId;
                ent["spatial"] ??= new JsonObject
                {
                    ["relation"] = "AgainstWall",
                    ["wall"] = "North",
                    ["alongWallNormalized"] = 0.0,
                    ["wallGapMeters"] = shape is "Table" or "KitchenIsland" ? 0.55 : 0.25
                };
            }
            else if (kind == "Furniture" && shape != "Chair")
            {
                focalFurnitureId ??= ent["id"]?.GetValue<string>();
                ent["spatial"] ??= new JsonObject
                {
                    ["relation"] = "AgainstWall",
                    ["wall"] = "North",
                    ["alongWallNormalized"] = 0.0,
                    ["wallGapMeters"] = 0.25
                };
            }
            else if (kind == "Landmark" && ent["spatial"] == null)
            {
                focalFurnitureId ??= ent["id"]?.GetValue<string>();
                ent["spatial"] = new JsonObject
                {
                    ["relation"] = "AtRoomNormalized",
                    ["normalizedRoomX"] = -0.55,
                    ["normalizedRoomZ"] = -0.50
                };
            }
        }

        if (primaryTableId != null)
        {
            foreach (var ent in entities.OfType<JsonObject>())
            {
                var shape = ent["shape"]?.GetValue<string>() ?? "";
                if (shape is "Chair" or "Armchair" && ent["spatial"] == null)
                {
                    ent["spatial"] = new JsonObject
                    {
                        ["relation"] = "Beside",
                        ["anchorEntityId"] = primaryTableId,
                        ["side"] = "Right",
                        ["distanceMeters"] = 0.15,
                        ["facingEntityId"] = primaryTableId
                    };
                }
                else if (shape is "Mug" or "Laptop" or "Lamp" or "Bottle" or "Bowl" or "Screen" &&
                         !(ent["name"]?.GetValue<string>() ?? "").Contains("projection", StringComparison.OrdinalIgnoreCase) &&
                         ent["spatial"] == null &&
                         ent["initialSurfaceEntityId"] == null &&
                         ent["initialHolderEntityId"] == null)
                {
                    ent["initialSurfaceEntityId"] = primaryTableId;
                    ent["spatial"] = new JsonObject
                    {
                        ["relation"] = "OnSurface",
                        ["anchorEntityId"] = primaryTableId,
                        ["surfaceU"] = shape == "Lamp" ? -0.32 : 0.04,
                        ["surfaceV"] = shape == "Lamp" ? -0.15 : 0.22
                    };
                }
            }
        }

        if (draft["actionClips"] is not JsonArray clips || clips.Count == 0)
        {
            var actorObj = entities.OfType<JsonObject>()
                .FirstOrDefault(e => e["kind"]?.GetValue<string>() is "Character" or "Animal");
            var actorId = actorObj?["id"]?.GetValue<string>();
            double dur = Stage3DOllamaHelper.ReadNum(draft["durationSec"], 10.0);
            var lower = (rawPrompt ?? "").ToLowerInvariant();
            var fallbackClips = new JsonArray();

            if (actorId != null)
            {
                if (actorObj!["placementHint"] == null && actorObj["initialPosition"] == null)
                    actorObj["placementHint"] = "southeast";

                var chairId = entities.OfType<JsonObject>()
                    .FirstOrDefault(e => e["shape"]?.GetValue<string>() is "Chair" or "Armchair")?["id"]?.GetValue<string>();
                var propId = entities.OfType<JsonObject>()
                    .FirstOrDefault(e => e["shape"]?.GetValue<string>() is "Mug" or "Bottle" or "Bowl")?["id"]?.GetValue<string>();
                var targetId = primaryTableId ?? focalFurnitureId;

                if (Regex.IsMatch(lower, @"\b(motionless|stationary|stands? still|feet (?:firmly )?planted)\b"))
                {
                    fallbackClips.Add(new JsonObject
                    {
                        ["entityId"] = actorId, ["startSec"] = 0, ["endSec"] = dur,
                        ["promptSpan"] = "remains stationary", ["action"] = "Idle"
                    });
                }
                else if (targetId != null)
                {
                    double walkEnd = Math.Round(dur * 0.52, 1);
                    fallbackClips.Add(new JsonObject
                    {
                        ["entityId"] = actorId,
                        ["startSec"] = 0.0,
                        ["endSec"] = walkEnd,
                        ["promptSpan"] = "approaches purposefully across the room",
                        ["action"] = lower.Contains("run") ? "RunTo" : lower.Contains("sneak") ? "SneakTo" : "WalkTo",
                        ["targetEntityId"] = targetId
                    });

                    if (propId != null && (lower.Contains("pick") || lower.Contains("mug") || lower.Contains("cup") || lower.Contains("clue")))
                    {
                        fallbackClips.Add(new JsonObject
                        {
                            ["entityId"] = actorId,
                            ["startSec"] = walkEnd,
                            ["endSec"] = dur,
                            ["promptSpan"] = "picks up the object attentively",
                            ["action"] = "PickUp",
                            ["heldObjectId"] = propId
                        });
                    }
                    else if (chairId != null && (lower.Contains("sit") || !lower.Contains("stand")))
                    {
                        fallbackClips.Add(new JsonObject
                        {
                            ["entityId"] = actorId,
                            ["startSec"] = walkEnd,
                            ["endSec"] = dur,
                            ["promptSpan"] = "settles smoothly into the chair",
                            ["action"] = "Sit",
                            ["targetEntityId"] = chairId
                        });
                    }
                    else
                    {
                        fallbackClips.Add(new JsonObject
                        {
                            ["entityId"] = actorId,
                            ["startSec"] = walkEnd,
                            ["endSec"] = dur,
                            ["promptSpan"] = "pauses and gestures expressively",
                            ["action"] = "Gesture",
                            ["targetEntityId"] = targetId
                        });
                    }
                }
                else
                {
                    double walkEnd = Math.Round(dur * 0.58, 1);
                    fallbackClips.Add(new JsonObject
                    {
                        ["entityId"] = actorId,
                        ["startSec"] = 0.0,
                        ["endSec"] = walkEnd,
                        ["promptSpan"] = "walks forward into the key light",
                        ["action"] = "WalkTo",
                        ["targetPosition"] = new JsonObject { ["x"] = 0.0, ["y"] = 0.0, ["z"] = 0.6 }
                    });
                    fallbackClips.Add(new JsonObject
                    {
                        ["entityId"] = actorId,
                        ["startSec"] = walkEnd,
                        ["endSec"] = dur,
                        ["promptSpan"] = "holds an expressive cinematic stance",
                        ["action"] = "Gesture"
                    });
                }
            }
            draft["actionClips"] = fallbackClips;
        }
    }
}

public sealed class OllamaStage3DCinematographer(IHttpClientFactory clients) : IStage3DCinematographer
{
    private const string SystemPrompt = """
        You are the Cinematographer Agent in AGCTOR's 3D Stage Graph (scene-stage-3d), optimized for local 30B models (qwen4:35b-a3b / gemma4:31b).
        FINAL GOAL: Design 6-DOF camera framing and smooth camera transitions that look breathtaking AND give an AI Video diffusion model clean, continuous 3D parallax and unmistakable subject framing!
        CRITICAL CINEMATOGRAPHY RULES:
        1. UNKNOWN STARTING CAMERA POSITION (when creativeBrief.cameraPositionWasInferred is true):
           - Use "framingMode": "SubjectTrack" (NOT ArchitecturalLock, NOT a frozen ScreenSpaceCompose lock) whenever the actor walks/runs.
           - DollyIn MUST use azimuthOffsetDeg between -12 and 12 (true world-Z push-in). Do not truck sideways.
           - Follow may use a mild ±18 three-quarter. Never HighAngle/Overhead unless the creator asked. Eye-level and heroic close-ups: pitchOffsetDeg <= 12, heightOffsetMeters <= 0.3 (69–79° top-down is a fail).
           - Keep any projection wall / Screen in frame (place it AgainstWall North behind the subject).
        2. UNKNOWN CAMERA TRANSITION (when creativeBrief.cameraTransitionWasInferred is true):
           - NEVER output Static unless the creator asked for locked-off, and NEVER "continuityIn": "Cut" inside an AI-Video clip.
           - EVERY shot after the first MUST be "continuityIn": "Blend" with "transitionDurationSec" >= 1.4. Keep each shot's azimuthOffsetDeg within 42 degrees of the previous shot — opposite-side 180° flips cause 20m+ camera jumps (the #1 critic failure).
           - When the subject is moving, set "movement": "Follow" (or DollyIn on the same Z-axis azimuth). Do not reverse camera side between consecutive shots.
           - For durations >= 6.5s: Shot 1 DollyIn or Follow / WS SubjectTrack -> Shot 2 Blend MCU SubjectTrack on the SAME camera side.
           - For shorter durations: 1 continuous SubjectTrack Follow or DollyIn.
        3. EXPLICIT CREATOR / REFERENCE LOCK:
           - Layout reference images may use "ArchitecturalLock" ONLY while the subject is stationary. If she walks, switch to SubjectTrack.
           - Honor requested LowAngle / HighAngle / Overhead / movement names.
           - Set targetEntityId to the subject of each scripted close-up, even a tiny animal. For an exchange include secondaryEntityId and frame both performers. Give the viewer time to see arrivals and departures.
        Supported enums:
        - "framingMode": SubjectTrack | ArchitecturalLock | ScreenSpaceCompose | TwoPointSpline
        - "shotSize": EWS | WS | MS | MCU | CU | ECU | OTS | POV | TwoShot
        - "angle": EyeLevel | LowAngle | HighAngle | DutchTilt | Overhead
        - "movement": Static | DollyIn | DollyOut | TruckLeft | TruckRight | OrbitLeft | OrbitRight | CraneUp | CraneDown | Follow | WhipPan | DollyZoom | Handheld
        - "continuityIn": Cut | Blend
        Ensure shots cover [0, durationSec] continuously without gaps!
        Return ONLY valid JSON:
        {
          "shots": [
            {
              "id": string,
              "startSec": number,
              "endSec": number,
              "promptSpan": string,
              "shotSize": string,
              "angle": string,
              "movement": string,
              "movementIntensity": number,
              "framingMode": string,
              "lensMm": number,
              "targetEntityId": string|null,
              "secondaryEntityId": string|null,
              "distanceMultiplier": number,
              "azimuthOffsetDeg": number,
              "heightOffsetMeters": number,
              "pitchOffsetDeg": number|null,
              "targetScreenU": number|null,
              "targetScreenV": number|null,
              "continuityIn": "Cut|Blend",
              "transitionDurationSec": number|null
            }
          ]
        }
        """;

    public async Task<JsonElement> PlanCinematographyAsync(
        SceneWorkspace workspace,
        IReadOnlyList<SceneShotStaging> priorStagings,
        SceneStage3DState state,
        CancellationToken ct)
    {
        state.CreativeBrief ??= Stage3DOllamaHelper.BuildOrUpdateCreativeBrief(state);
        var draft = Stage3DOllamaHelper.CloneDraftOrDefault(state);
        var images = Stage3DOllamaHelper.ExtractImages(state.Input.ReferenceImages);
        var priorCam = priorStagings.LastOrDefault()?.CameraShots.LastOrDefault();

        var context = JsonSerializer.Serialize(new
        {
            prompt = state.Input.Prompt,
            durationSec = draft["durationSec"],
            attempt = state.Attempt,
            guidance = state.GuidanceNote,
            directorCreativeBrief = Stage3DOllamaHelper.BriefForRequest(state),
            annotations = state.Input.Annotations,
            criticCameraFixes = state.LatestCritique?.ConcreteFixes ?? state.LatestCritique?.Issues,
            directorRepairOrder = state.PendingRepairs,
            set = draft["set"],
            entities = draft["entities"],
            actionClips = draft["actionClips"],
            currentShots = draft["shots"],
            priorShotEndingCamera = priorCam,
            latestTelemetryShots = state.LatestDiagnostics is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("shots", out var s) ? s : (JsonElement?)null
        }, Stage3DOllamaHelper.WebJson);

        try
        {
            var reply = await Stage3DOllamaHelper.ChatJsonAsync(clients, state.Model, SystemPrompt, context, images, ct);
            if (reply != null && Stage3DOllamaHelper.GetNodeCI(reply, "shots", "cameraShots", "cameras") is JsonArray shots && shots.Count > 0)
            {
                draft["shots"] = NormalizeAndEnrichShots(shots, draft, state);
                return JsonSerializer.Deserialize<JsonElement>(draft.ToJsonString(), Stage3DOllamaHelper.WebJson);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // Fall through to smart cinematic autocomposer fallback below
        }

        if (draft["shots"] is not JsonArray existing || existing.Count == 0)
        {
            draft["shots"] = SynthesizeCinematicDefaultShots(draft, state);
        }
        else
        {
            draft["shots"] = NormalizeAndEnrichShots(existing, draft, state);
        }

        return JsonSerializer.Deserialize<JsonElement>(draft.ToJsonString(), Stage3DOllamaHelper.WebJson);
    }

    private static JsonArray NormalizeAndEnrichShots(JsonArray rawShots, JsonObject draft, SceneStage3DState state)
    {
        var prompt = state.Input.Prompt ?? "";
        bool explicitHardCut = Stage3DOllamaHelper.HasExplicitHardCut(prompt);
        bool explicitStatic = Stage3DOllamaHelper.HasExplicitStaticCamera(prompt);
        bool explicitTransition = Stage3DOllamaHelper.HasExplicitCameraTransition(prompt);
        bool explicitPos = Stage3DOllamaHelper.HasExplicitCameraPosition(prompt);
        bool hasLayoutRef = state.Input.ReferenceImages?.Any(r => string.Equals(r.Role, "Layout", StringComparison.OrdinalIgnoreCase)) == true;

        var actorId = (draft["entities"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(e => e["kind"]?.GetValue<string>() is "Character" or "Animal")?["id"]?.GetValue<string>();

        var result = new JsonArray();
        int idx = 0;
        foreach (var s in rawShots.OfType<JsonObject>())
        {
            var clone = (JsonObject)s.DeepClone();
            clone["id"] ??= $"shot_{idx + 1}";
            if (clone["targetEntityId"] == null && actorId != null)
                clone["targetEntityId"] = actorId;

            if (idx > 0 && !explicitHardCut)
            {
                clone["continuityIn"] = "Blend";
                clone["transitionDurationSec"] = Math.Max(ReadNum(clone["transitionDurationSec"], 1.4), 1.4);
            }

            if (idx > 0 && result[idx - 1] is JsonObject prev)
            {
                double prevAz = ReadNum(prev["azimuthOffsetDeg"], 0);
                double az = ReadNum(clone["azimuthOffsetDeg"], prevAz);
                double delta = az - prevAz;
                while (delta > 180) delta -= 360;
                while (delta < -180) delta += 360;
                if (Math.Abs(delta) > 42)
                    clone["azimuthOffsetDeg"] = prevAz + Math.Clamp(delta, -42, 42);
            }

            idx++;
            result.Add(clone);
        }

        // If a 30B LLM emitted 1 plain unmotivated Static shot when neither position nor transition was specified,
        // upgrade to a smooth parallax move or 2-phase Blend transition — do this BEFORE Follow conversion
        // so a walking actor still gets WS→MCU rather than a single Follow lock.
        if (result.Count == 1 && !explicitTransition && !explicitStatic && !hasLayoutRef)
        {
            var only = (JsonObject)result[0]!;
            var move = only["movement"]?.GetValue<string>() ?? "";
            if (string.Equals(move, "Static", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(move))
            {
                double dur = ReadNum(draft["durationSec"], 10.0);
                bool hasActions = (draft["actionClips"] as JsonArray)?.Count > 1;
                if (dur >= 6.5 && hasActions && !explicitPos)
                    result = SynthesizeCinematicDefaultShots(draft, state);
                else
                {
                    only["movement"] = "DollyIn";
                    only["movementIntensity"] = 0.85;
                    if (!explicitPos && only["targetScreenU"] == null)
                    {
                        only["framingMode"] = "SubjectTrack";
                        only["targetScreenU"] = 0.38;
                        only["targetScreenV"] = 0.38;
                        only["azimuthOffsetDeg"] ??= 24.0;
                    }
                }
            }
        }

        // Walking still needs SubjectTrack (even with a layout still) so she stays framed.
        // Keep requested Dolly/Truck — only unmotivated Static becomes Follow.
        if (DraftHasTravel(draft))
        {
            foreach (var shot in result.OfType<JsonObject>())
            {
                var framing = shot["framingMode"]?.GetValue<string>() ?? "";
                if (string.Equals(framing, "TwoPointSpline", StringComparison.OrdinalIgnoreCase))
                    continue;
                shot["framingMode"] = "SubjectTrack";
                var move = shot["movement"]?.GetValue<string>() ?? "";
                if (!explicitStatic && (string.IsNullOrWhiteSpace(move) || move.Equals("Static", StringComparison.OrdinalIgnoreCase)))
                    shot["movement"] = "Follow";
            }
        }

        bool explicitHigh = prompt.Contains("high angle", StringComparison.OrdinalIgnoreCase)
            || prompt.Contains("overhead", StringComparison.OrdinalIgnoreCase)
            || prompt.Contains("bird", StringComparison.OrdinalIgnoreCase);
        bool explicitLow = prompt.Contains("low angle", StringComparison.OrdinalIgnoreCase)
            || prompt.Contains("heroic", StringComparison.OrdinalIgnoreCase);

        foreach (var shot in result.OfType<JsonObject>())
        {
            var angle = shot["angle"]?.GetValue<string>() ?? "EyeLevel";
            if (!explicitHigh && (angle.Equals("HighAngle", StringComparison.OrdinalIgnoreCase) || angle.Equals("Overhead", StringComparison.OrdinalIgnoreCase)))
                shot["angle"] = explicitLow ? "LowAngle" : "EyeLevel";

            double pitch = ReadNum(shot["pitchOffsetDeg"], 0);
            double height = ReadNum(shot["heightOffsetMeters"], 0);
            if (!explicitHigh)
            {
                if (pitch > 16) shot["pitchOffsetDeg"] = explicitLow ? -12.0 : 4.0;
                if (height > 0.35) shot["heightOffsetMeters"] = 0.2;
            }

            var move = shot["movement"]?.GetValue<string>() ?? "";
            if (move.Equals("DollyIn", StringComparison.OrdinalIgnoreCase))
                shot["azimuthOffsetDeg"] = Math.Clamp(ReadNum(shot["azimuthOffsetDeg"], 0), -18, 18);
        }

        for (int i = 1; i < result.Count; i++)
        {
            if (result[i] is not JsonObject shot || result[i - 1] is not JsonObject prev) continue;
            double prevAz = ReadNum(prev["azimuthOffsetDeg"], 0);
            double az = ReadNum(shot["azimuthOffsetDeg"], prevAz);
            double delta = az - prevAz;
            while (delta > 180) delta -= 360;
            while (delta < -180) delta += 360;
            if (Math.Abs(delta) > 42)
                shot["azimuthOffsetDeg"] = prevAz + Math.Clamp(delta, -42, 42);
        }

        ApplyDirectorRepairs(result, state.PendingRepairs);
        return result;
    }

    /// <summary>Honor the 3D Director's typed repair order (pitch / Z-dolly / framing / continuity). A finding with ShotId only mutates that shot.</summary>
    private static void ApplyDirectorRepairs(JsonArray shots, List<Stage3DRepairFinding>? repairs)
    {
        if (repairs is not { Count: > 0 }) return;
        foreach (var shot in shots.OfType<JsonObject>())
        {
            var id = shot["id"]?.GetValue<string>();
            foreach (var finding in repairs)
            {
                if (!string.IsNullOrWhiteSpace(finding.ShotId) &&
                    !string.Equals(finding.ShotId, id, StringComparison.OrdinalIgnoreCase))
                    continue;

                switch (finding.Code.ToLowerInvariant())
                {
                    case "pitch_too_steep":
                        shot["pitchOffsetDeg"] = 4.0;
                        shot["heightOffsetMeters"] = 0.2;
                        var ang = shot["angle"]?.GetValue<string>() ?? "";
                        if (ang.Equals("HighAngle", StringComparison.OrdinalIgnoreCase) ||
                            ang.Equals("Overhead", StringComparison.OrdinalIgnoreCase))
                            shot["angle"] = "EyeLevel";
                        break;
                    case "dolly_not_forward":
                        shot["azimuthOffsetDeg"] = 0.0;
                        if ((shot["movement"]?.GetValue<string>() ?? "").StartsWith("Truck", StringComparison.OrdinalIgnoreCase))
                            shot["movement"] = "DollyIn";
                        break;
                    case "target_out_of_frame":
                    case "abrupt_camera_jump":
                    case "shot_camera_jump":
                        shot["framingMode"] = "SubjectTrack";
                        if (shot["continuityIn"] is not null || shots.IndexOf(shot) > 0)
                            shot["continuityIn"] = "Blend";
                        var mv = shot["movement"]?.GetValue<string>() ?? "";
                        if (mv.Equals("Static", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(mv))
                            shot["movement"] = "Follow";
                        break;
                }
            }
        }
    }

    private static bool DraftHasTravel(JsonObject draft) =>
        (draft["actionClips"] as JsonArray)?.OfType<JsonObject>().Any(c =>
        {
            var a = c["action"]?.GetValue<string>() ?? "";
            return a.Contains("Walk", StringComparison.OrdinalIgnoreCase)
                || a.Contains("Run", StringComparison.OrdinalIgnoreCase)
                || a.Contains("Sneak", StringComparison.OrdinalIgnoreCase)
                || a.Contains("Drive", StringComparison.OrdinalIgnoreCase)
                || a.Contains("Fly", StringComparison.OrdinalIgnoreCase)
                || a.Contains("Glide", StringComparison.OrdinalIgnoreCase);
        }) == true;

    private static double ReadNum(JsonNode? node, double fallback)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return l;
        }
        return fallback;
    }

    private static JsonArray SynthesizeCinematicDefaultShots(JsonObject draft, SceneStage3DState state)
    {
        double dur = ReadNum(draft["durationSec"], Stage3DOllamaHelper.ResolvedDurationSec(state));
        var actorId = (draft["entities"] as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(e => e["kind"]?.GetValue<string>() is "Character" or "Animal")?["id"]?.GetValue<string>();
        var prompt = state.Input.Prompt ?? "";
        bool hasLayoutRef = state.Input.ReferenceImages?.Any(r => string.Equals(r.Role, "Layout", StringComparison.OrdinalIgnoreCase)) == true ||
                            prompt.Contains("reference", StringComparison.OrdinalIgnoreCase);
        bool lowAngle = prompt.Contains("low angle", StringComparison.OrdinalIgnoreCase) ||
                        prompt.Contains("low-angle", StringComparison.OrdinalIgnoreCase) ||
                        prompt.Contains("heroic", StringComparison.OrdinalIgnoreCase);
        bool explicitStatic = Stage3DOllamaHelper.HasExplicitStaticCamera(prompt);
        bool hasTravel = DraftHasTravel(draft);
        // Layout stills may lock the room only while the subject is stationary.
        bool layoutLock = hasLayoutRef && !hasTravel && !explicitStatic;

        var windows = SceneShotDuration.ShotWindows(prompt);
        if (windows.Count >= 2)
        {
            var planned = new JsonArray();
            for (int i = 0; i < windows.Count; i++)
            {
                double start = windows[i].StartSec;
                double end = i == windows.Count - 1 ? dur : windows[i].EndSec;
                bool first = i == 0;
                planned.Add(new JsonObject
                {
                    ["id"] = $"shot_{i + 1}",
                    ["startSec"] = start,
                    ["endSec"] = end,
                    ["promptSpan"] = first ? "establishing coverage for clip 1" : $"continuous coverage for clip {i + 1}",
                    ["shotSize"] = first ? "WS" : i == windows.Count - 1 ? "MCU" : "MS",
                    ["angle"] = lowAngle && first ? "LowAngle" : "EyeLevel",
                    ["movement"] = explicitStatic ? "Static" : first ? "Follow" : "Follow",
                    ["movementIntensity"] = 0.8,
                    ["framingMode"] = layoutLock ? "ArchitecturalLock" : "SubjectTrack",
                    ["targetScreenU"] = layoutLock ? null : 0.44,
                    ["targetScreenV"] = layoutLock ? null : 0.38,
                    ["azimuthOffsetDeg"] = first ? 0.0 : -12.0,
                    ["lensMm"] = first ? 28.0 : i == windows.Count - 1 ? 50.0 : 35.0,
                    ["targetEntityId"] = actorId,
                    ["continuityIn"] = first ? "Cut" : "Blend",
                    ["transitionDurationSec"] = first ? null : 1.4
                });
            }
            return planned;
        }

        if (layoutLock || explicitStatic || (dur < 6.5 && !hasTravel))
        {
            return new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "shot_1",
                    ["startSec"] = 0.0,
                    ["endSec"] = dur,
                    ["promptSpan"] = layoutLock ? "architectural reference lock" : "three-quarter rule-of-thirds dolly-in",
                    ["shotSize"] = layoutLock ? "WS" : "MS",
                    ["angle"] = lowAngle ? "LowAngle" : "EyeLevel",
                    ["movement"] = explicitStatic ? "Static" : "DollyIn",
                    ["movementIntensity"] = 0.85,
                    ["framingMode"] = layoutLock ? "ArchitecturalLock" : "SubjectTrack",
                    ["targetScreenU"] = layoutLock ? null : 0.38,
                    ["targetScreenV"] = layoutLock ? null : 0.38,
                    ["azimuthOffsetDeg"] = 0.0,
                    ["lensMm"] = layoutLock ? 28.0 : 35.0,
                    ["targetEntityId"] = actorId
                }
            };
        }

        double split = Math.Round(dur * 0.56, 1);
        return new JsonArray
        {
            new JsonObject
            {
                ["id"] = "shot_1",
                ["startSec"] = 0.0,
                ["endSec"] = split,
                ["promptSpan"] = "establishing three-quarter tracking frame with lead room",
                ["shotSize"] = "WS",
                ["angle"] = lowAngle ? "LowAngle" : "EyeLevel",
                    ["movement"] = "Follow",
                    ["movementIntensity"] = 0.85,
                    ["framingMode"] = "SubjectTrack",
                    ["targetScreenU"] = 0.60,
                ["targetScreenV"] = 0.40,
                ["azimuthOffsetDeg"] = -26.0,
                ["lensMm"] = 28.0,
                ["targetEntityId"] = actorId,
                ["continuityIn"] = "Cut",
                ["continuityOut"] = "Blend"
            },
            new JsonObject
            {
                ["id"] = "shot_2",
                ["startSec"] = split,
                ["endSec"] = dur,
                ["promptSpan"] = "smooth continuous blend transition into character medium close-up",
                ["shotSize"] = "MCU",
                ["angle"] = "EyeLevel",
                    ["movement"] = "Follow",
                    ["movementIntensity"] = 0.70,
                    ["framingMode"] = "SubjectTrack",
                    ["targetScreenU"] = 0.44,
                ["targetScreenV"] = 0.38,
                ["azimuthOffsetDeg"] = -12.0,
                ["lensMm"] = 50.0,
                ["targetEntityId"] = actorId,
                ["continuityIn"] = "Blend",
                ["transitionDurationSec"] = 1.4
            }
        };
    }
}

public sealed class OllamaStage3DVisionCritic(IHttpClientFactory clients) : IStage3DVisionCritic
{
    private const string CriticSystemPrompt = """
        You are the 3D Vision Critic in AGCTOR's 3D Stage Graph (scene-stage-3d), optimized for local 30B vision models (qwen4:35b-a3b / gemma4:31b).
        You inspect THREE sources of evidence for the compiled 3D stage:
        1. Creator reference images (if provided)
        2. Rendered 3D viewport frames (Camera Perspective Clay frames + Top-Down Orthographic Blueprint floorplan with grid & camera wedge, if attached)
        3. Deterministic 3D Frustum & Contact Telemetry JSON (exact entity positions, surface contacts, camera pitch/azimuth/lens, screen-space [u,v] projections, screenTrajectorySummary, and physics/occlusion issues).
        EVALUATION CRITERIA (BOTH CREATOR INTENT & AI-VIDEO USEFULNESS):
        - Does the 3D scene capture the creator's movie scenario and emotional intention (filling missing props/actions sensibly when the prompt was sparse)?
        - Are object placement, tabletop surface contacts, and room proportions physically clean?
        - Is the starting camera position well-composed (clear subject silhouette, no obstacle blocking the actor, rule-of-thirds or requested framing) and is the camera transition smooth (no abrupt unrequested jump cuts, 20m+ shot-to-shot camera jumps, or dead unmotivated static camera)?
        - While the subject walks, is she still framed (framingMode=SubjectTrack + Follow)? Fail the stage if telemetry shows camera jumped between shots or the subject left the viewport.
        - Eye-level and heroic close-ups must NOT be top-down (pitch > 22° or 69–79°). Fail on pitch_too_steep. DollyIn must move on world Z, not truck. A projection wall / Screen must stay in frame (AgainstWall North).
        If any real defect exists, set "passed": false, pick the single primary "targetAgent" responsible ("Set & Asset Architect" for room dimensions/openings/missing props/shapes, "Spatial Blocking agent" for object positions/surfaces/actor paths, or "Cinematographer" for camera angle/framingMode/lens/distance/movement/transition), and give specific numeric/relational "concreteFixes".
        Also emit "findings": [{ "code": "pitch_too_steep|dolly_not_forward|backdrop_out_of_frame|target_out_of_frame|abrupt_camera_jump", "targetAgent": "...", "shotId": string|null, "fix": string }] so the 3D Director can dispatch a repair order to that agent. Do not ask a human. Stay on local Ollama — never call frontier APIs.
        Return ONLY valid JSON: { "passed": boolean, "score": integer (0..100), "targetAgent": "Set & Asset Architect"|"Spatial Blocking agent"|"Cinematographer", "summary": string, "issues": [string], "concreteFixes": [string], "findings": [object], "rootCauseExplanation": string }.
        """;

    public async Task<Stage3DCritiqueReport> EvaluateAsync(
        SceneStage3DState state,
        Cynelo3DDiagnosticBundle bundle,
        CancellationToken ct)
    {
        var detIssues = new List<(string Severity, string TargetAgent, string Message, string? Code, string? ShotId)>();
        int detScore = 92;

        if (bundle.Diagnostics.ValueKind == JsonValueKind.Object)
        {
            detScore = JsonElementValues.ReadInt(bundle.Diagnostics, "qualityScore", detScore);
            if (JsonElementValues.TryArray(bundle.Diagnostics, "issues", out var issArr))
            {
                foreach (var item in issArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var sev = JsonElementValues.ReadString(item, "severity", "warning");
                    var target = JsonElementValues.ReadString(item, "targetAgent", "Spatial Blocking agent");
                    var msg = JsonElementValues.ReadString(item, "message");
                    var code = JsonElementValues.ReadStringOrNull(item, "code");
                    var shotId = JsonElementValues.ReadStringOrNull(item, "shotId");
                    if (!string.IsNullOrWhiteSpace(msg) || !string.IsNullOrWhiteSpace(code))
                        detIssues.Add((sev, target, msg, code, shotId));
                }
            }
        }

        var refImages = Stage3DOllamaHelper.ExtractImages(state.Input.ReferenceImages, maxCount: 2);
        var renderImages = bundle.VisualFrames
            .Select(f => f.Base64)
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .Take(4);
        var allImages = refImages.Concat(renderImages).ToArray();

        var evidenceContext = JsonSerializer.Serialize(new
        {
            prompt = state.Input.Prompt,
            guidance = state.GuidanceNote,
            directorCreativeBrief = Stage3DOllamaHelper.BriefForRequest(state),
            attempt = state.Attempt,
            maxAttempts = state.MaxAutoIterations,
            attachedImageOrder = new
            {
                creatorReferenceCount = refImages.Length,
                renderedStageFrameDescriptions = bundle.VisualFrames.Take(4).Select(f => $"{f.Pass} @ {f.TimeSec:0.00}s ({f.CameraDescription})")
            },
            deterministicTelemetry = bundle.Diagnostics
        }, Stage3DOllamaHelper.WebJson);

        try
        {
            var reply = await Stage3DOllamaHelper.ChatJsonAsync(clients, state.Model, CriticSystemPrompt, evidenceContext, allImages, ct);
            if (reply != null)
            {
                bool llmPassed = Stage3DOllamaHelper.GetNodeCI(reply, "passed")?.GetValue<bool>() ?? (detIssues.Count == 0);
                int llmScore = Math.Clamp(Stage3DOllamaHelper.GetNodeCI(reply, "score")?.GetValue<int>() ?? detScore, 0, 100);
                string target = NormalizeTargetAgent(Stage3DOllamaHelper.GetNodeCI(reply, "targetAgent")?.GetValue<string>());
                var issues = Stage3DOllamaHelper.GetNodeCI(reply, "issues") is JsonArray ia
                    ? ia.Select(x => x?.GetValue<string>() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : [];
                var fixes = Stage3DOllamaHelper.GetNodeCI(reply, "concreteFixes", "fixes") is JsonArray fa
                    ? fa.Select(x => x?.GetValue<string>() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : [];

                foreach (var (sev, detTarget, msg, code, _) in detIssues)
                {
                    if (!string.IsNullOrWhiteSpace(msg) &&
                        !issues.Any(i => i.Contains(msg[..Math.Min(24, msg.Length)], StringComparison.OrdinalIgnoreCase)))
                        issues.Add(msg);
                    bool continuityFail = sev == "error"
                        || (!string.IsNullOrWhiteSpace(code) && Stage3DDirectorRepairRouter.SelfHealCodes.Contains(code))
                        || msg.Contains("jumped", StringComparison.OrdinalIgnoreCase)
                        || msg.Contains("outside the viewport", StringComparison.OrdinalIgnoreCase)
                        || msg.Contains("pitch", StringComparison.OrdinalIgnoreCase)
                        || msg.Contains("top-down", StringComparison.OrdinalIgnoreCase)
                        || msg.Contains("projection", StringComparison.OrdinalIgnoreCase)
                        || msg.Contains("dolly", StringComparison.OrdinalIgnoreCase);
                    if (continuityFail)
                    {
                        llmPassed = false;
                        llmScore = Math.Min(llmScore, 68);
                        target = NormalizeTargetAgent(detTarget);
                    }
                }

                if (issues.Count > 0 && !llmPassed && fixes.Count == 0)
                    fixes.AddRange(issues);

                var findings = MergeFindings(detIssues, reply, target);
                if (findings.Count > 0)
                    target = findings[0].TargetAgent;

                var summary = Stage3DOllamaHelper.GetNodeCI(reply, "summary")?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(summary))
                    summary = llmPassed
                        ? "3D layout, surface contacts, and smooth AI-video camera choreography verified."
                        : issues.FirstOrDefault() ?? "3D stage needs refinement.";

                return new Stage3DCritiqueReport(
                    Passed: llmPassed,
                    Score: Math.Min(detScore, llmScore),
                    TargetAgent: target,
                    Summary: summary!,
                    Issues: issues,
                    ConcreteFixes: findings.Count > 0 ? findings.Select(f => f.Fix).ToList() : fixes,
                    RootCauseExplanation: Stage3DOllamaHelper.GetNodeCI(reply, "rootCauseExplanation")?.GetValue<string>(),
                    ModelUsed: OllamaRuntimeConfiguration.GetVisionModel(),
                    Findings: findings);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // Fall through to deterministic telemetry verdict when Ollama vision is unreachable
        }

        bool detPassed = detIssues.All(i => i.Severity != "error") && detScore >= 85;
        string primaryTarget = detIssues.FirstOrDefault().TargetAgent is { Length: > 0 } dt
            ? NormalizeTargetAgent(dt)
            : "Cinematographer";
        var issueStrings = detIssues.Select(i => i.Message).Where(m => !string.IsNullOrWhiteSpace(m)).ToList();
        var detFindings = MergeFindings(detIssues, null, primaryTarget);
        if (detFindings.Count > 0)
            primaryTarget = detFindings[0].TargetAgent;
        return new Stage3DCritiqueReport(
            Passed: detPassed,
            Score: detScore,
            TargetAgent: primaryTarget,
            Summary: detPassed
                ? "Deterministic spatial contact and camera frustum checks passed."
                : issueStrings.FirstOrDefault() ?? detFindings.FirstOrDefault()?.Message ?? "Spatial or camera framing constraints require adjustment.",
            Issues: issueStrings.Count > 0 ? issueStrings : detFindings.Select(f => f.Message ?? f.Fix).ToList(),
            ConcreteFixes: detFindings.Count > 0 ? detFindings.Select(f => f.Fix).ToList() : issueStrings,
            RootCauseExplanation: detPassed ? null : string.Join(" ", (issueStrings.Count > 0 ? issueStrings : detFindings.Select(f => f.Fix)).Take(2)),
            ModelUsed: "deterministic-frustum-telemetry",
            Findings: detFindings);
    }

    public async Task<string> ExplainThreeAttemptFailureAsync(SceneStage3DState state, CancellationToken ct)
    {
        var best = state.BestCandidate;
        var lastIssues = state.LatestCritique?.Issues ?? [];
        var rootHint = state.LatestCritique?.RootCauseExplanation;

        var fallbackExplanation = BuildConciseFallbackExplanation(state, best, lastIssues, rootHint);
        if (state.LatestCritique?.Findings is { Count: > 0 } findings &&
            findings.All(f => f.Code == "target_out_of_frame" && !string.IsNullOrWhiteSpace(f.ShotId)))
        {
            var shots = string.Join(", ", findings.Select(f => f.ShotId).Distinct());
            return BuildConciseFallbackExplanation(state, best, lastIssues,
                $"The camera lost its subject in {shots}. Try a wider view or a cut at the transition.");
        }

        try
        {
            const string explainSystem = """
                Summarize in 2 short, plain-English sentences WHY the 3D agents could not satisfy every constraint after the supplied attempts,
                and mention which attempt got closest so the creator can either accept it or guide the 3D Director.
                Return JSON: { "explanation": string }.
                """;
            var payload = JsonSerializer.Serialize(new
            {
                prompt = state.Input.Prompt,
                attempts = state.Attempts.Select(a => new { a.Attempt, a.Score, a.TargetAgent, a.Issues }),
                bestAttempt = best == null ? null : new { best.Attempt, best.Score, best.Revision },
                latestRootCause = rootHint
            }, Stage3DOllamaHelper.WebJson);

            var reply = await Stage3DOllamaHelper.ChatJsonAsync(clients, state.Model, explainSystem, payload, null, ct, timeoutSeconds: 30);
            var text = Stage3DOllamaHelper.GetNodeCI(reply ?? new JsonObject(), "explanation")?.GetValue<string>()?.Trim();
            if (!string.IsNullOrWhiteSpace(text) && text.Length <= 650)
                return text;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // Use crisp deterministic synthesis
        }

        return fallbackExplanation;
    }

    private static string BuildConciseFallbackExplanation(
        SceneStage3DState state,
        Stage3DBestCandidate? best,
        IReadOnlyList<string> lastIssues,
        string? rootHint)
    {
        var coreReason = !string.IsNullOrWhiteSpace(rootHint)
            ? rootHint.Trim()
            : lastIssues.Count > 0
                ? string.Join(" ", lastIssues.Take(2))
                : "The requested camera angle and object layout conflicted within the current room bounds.";
        var bestNote = best != null
            ? $" Attempt #{best.Attempt} (rev {best.Revision}, score {best.Score}/100) got closest."
            : "";
        return $"Paused after {state.Attempt} attempts. {coreReason}{bestNote}";
    }

    private static string NormalizeTargetAgent(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Cinematographer";
        if (raw.Contains("Architect", StringComparison.OrdinalIgnoreCase) || raw.Contains("Set", StringComparison.OrdinalIgnoreCase) || raw.Contains("Asset", StringComparison.OrdinalIgnoreCase))
            return "Set & Asset Architect";
        if (raw.Contains("Block", StringComparison.OrdinalIgnoreCase) || raw.Contains("Spatial", StringComparison.OrdinalIgnoreCase) || raw.Contains("Layout", StringComparison.OrdinalIgnoreCase))
            return "Spatial Blocking agent";
        return "Cinematographer";
    }

    private static List<Stage3DRepairFinding> MergeFindings(
        List<(string Severity, string TargetAgent, string Message, string? Code, string? ShotId)> detIssues,
        JsonObject? llmReply,
        string fallbackTarget)
    {
        var merged = new List<Stage3DRepairFinding>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(Stage3DRepairFinding finding)
        {
            if (string.IsNullOrWhiteSpace(finding.Code)) return;
            // A generic model hint must not turn a precise telemetry repair into a global edit.
            if (string.IsNullOrWhiteSpace(finding.ShotId) &&
                merged.Any(f => string.Equals(f.Code, finding.Code, StringComparison.OrdinalIgnoreCase))) return;
            if (!seen.Add($"{finding.Code}:{finding.ShotId}")) return;
            merged.Add(finding);
        }

        foreach (var issue in detIssues)
        {
            var code = issue.Code;
            if (string.IsNullOrWhiteSpace(code))
                code = Stage3DDirectorRepairRouter.InferFromProse([issue.Message], [], issue.TargetAgent).FirstOrDefault()?.Code;
            if (string.IsNullOrWhiteSpace(code)) continue;
            Add(Stage3DDirectorRepairRouter.FromTelemetry(code, issue.TargetAgent, issue.ShotId, issue.Message));
        }

        if (llmReply != null && Stage3DOllamaHelper.GetNodeCI(llmReply, "findings", "repairFindings") is JsonArray llmFindings)
        {
            foreach (var node in llmFindings.OfType<JsonObject>())
            {
                var code = node["code"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(code)) continue;
                Add(Stage3DDirectorRepairRouter.FromTelemetry(
                    code,
                    node["targetAgent"]?.GetValue<string>() ?? fallbackTarget,
                    node["shotId"]?.GetValue<string>(),
                    node["fix"]?.GetValue<string>() ?? node["message"]?.GetValue<string>()));
            }
        }

        if (merged.Count == 0)
            merged.AddRange(Stage3DDirectorRepairRouter.InferFromProse(detIssues.Select(i => i.Message), [], fallbackTarget));

        return merged;
    }
}
