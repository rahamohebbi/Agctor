using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgctorSDK.Core.Ollama;
using AgctorSDK.Core.SceneMemory;

namespace AgctorSDK.Host.Services.Stage3DWorkflow;

internal static class Stage3DOllamaHelper
{
    public static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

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

    public static async Task<JsonObject?> ChatJsonAsync(
        IHttpClientFactory clients,
        string model,
        string systemPrompt,
        string userPrompt,
        string[]? base64Images,
        int timeoutSeconds,
        CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 15, 240)));

        var effectiveModel = base64Images is { Length: > 0 }
            ? (string.IsNullOrWhiteSpace(OllamaRuntimeConfiguration.GetVisionModel()) ? model : OllamaRuntimeConfiguration.GetVisionModel())
            : model;
        if (string.IsNullOrWhiteSpace(effectiveModel))
            effectiveModel = OllamaRuntimeConfiguration.GetDefaultModel();

        object userMsg = base64Images is { Length: > 0 }
            ? new { role = "user", content = userPrompt, images = base64Images }
            : new { role = "user", content = userPrompt };

        using var http = clients.CreateClient("SceneVideoPlanner");
        using var res = await http.PostAsJsonAsync(
            OllamaRuntimeConfiguration.GetApiUrlWithTrailingSlash() + "api/chat",
            new
            {
                model = effectiveModel,
                stream = false,
                think = false,
                format = "json",
                messages = new object[]
                {
                    new { role = "system", content = systemPrompt },
                    userMsg
                },
                options = new { temperature = 0.15, num_ctx = 16384, num_predict = 4096 }
            },
            deadline.Token);

        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<JsonElement>(WebJson, deadline.Token);
        var content = body.GetProperty("message").GetProperty("content").GetString() ?? "{}";
        return JsonNode.Parse(content) as JsonObject;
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
            ["durationSec"] = state.Input.DurationSeconds is > 0 ? state.Input.DurationSeconds.Value : 10.0,
            ["autoDuration"] = state.Input.AutoDuration,
            ["aspectRatio"] = string.IsNullOrWhiteSpace(state.Input.AspectRatio) ? "16:9" : state.Input.AspectRatio
        };
    }
}

public sealed class OllamaStage3DSetArchitect(IHttpClientFactory clients) : IStage3DSetArchitect
{
    private const string SystemPrompt = """
        You are the Set & Asset Architect in AGCTOR's 3D Stage Graph (scene-stage-3d).
        Your responsibility: design an accurate architectural room/set (dimensions in meters + exact window/door openings matching any reference images)
        and declare all participating 3D entities with real-world scales and rich Tier 1 semantic shapes or multi-part kitbash recipes.
        Supported entity shapes: Mannequin, Quadruped, Bird, Table, Desk, Chair, Sofa, Armchair, Bed, Counter, KitchenIsland, Bookshelf, Appliance, Doorway, Window, Stairs, Mug, Bottle, Bowl, Laptop, Screen, Lamp, Plant, Car, Pillar, Tree, Kitbash, Box, Cylinder, Sphere.
        When an object is novel (not covered by standard shapes), set "shape": "Kitbash" and populate "asset": { "sourceKind": "ParametricKitbash", "kitbashParts": [{ "name": "base", "primitive": "Box|Cylinder|Sphere", "localCenter": {"x":0,"y":0.2,"z":0}, "size": {"x":0.8,"y":0.4,"z":0.8} }] }.
        When reference images show an interior room, match its realistic proportions (e.g. 4.5m x 5.5m x 3.0m for a small studio room, not 10m x 10m) and place wall openings ("openings": [{"kind":"Window|Doorway","wall":"North|South|East|West","offsetMeters":0,"widthMeters":1.4,"heightMeters":1.4,"sillHeightMeters":0.95}]).
        Reuse Scene Memory entity IDs verbatim when provided! Never include unrelated catalog characters not mentioned in the prompt.
        Return JSON: { "title": string, "durationSec": number, "set": { "name": string, "environmentType": "InteriorRoom|ExteriorStreet|Corridor|OpenStage", "width": number, "depth": number, "height": number, "atmosphere": string, "openings": [...] }, "entities": [ { "id": string, "name": string, "kind": "Character|Animal|Bird|Furniture|Prop|Vehicle|Landmark", "shape": string, "scale": {"x":number,"y":number,"z":number}, "asset": {...} } ] }.
        """;

    public async Task<JsonElement> DesignSetAndAssetsAsync(
        SceneWorkspace workspace,
        IReadOnlyList<SceneSetBlueprint> existingBlueprints,
        IReadOnlyList<SceneEntitySpatialProfile> existingProfiles,
        SceneStage3DState state,
        CancellationToken ct)
    {
        var draft = Stage3DOllamaHelper.CloneDraftOrDefault(state);
        var images = Stage3DOllamaHelper.ExtractImages(state.Input.ReferenceImages);
        var context = JsonSerializer.Serialize(new
        {
            prompt = state.Input.Prompt,
            attempt = state.Attempt,
            guidance = state.GuidanceNote,
            criticFeedbackToFix = state.LatestCritique?.ConcreteFixes ?? state.LatestCritique?.Issues,
            currentDraft = state.DraftDocument,
            sceneMemoryEntities = workspace.Entities.Select(e => new { e.Id, e.Name, e.Kind }),
            savedSetBlueprints = existingBlueprints,
            savedEntityProfiles = existingProfiles,
            referenceImageRoles = state.Input.ReferenceImages?.Select((r, i) => new { index = i + 1, r.Name, r.Role })
        }, Stage3DOllamaHelper.WebJson);

        try
        {
            var reply = await Stage3DOllamaHelper.ChatJsonAsync(clients, state.Model, SystemPrompt, context, images, 120, ct);
            if (reply != null)
            {
                if (reply["title"] != null) draft["title"] = reply["title"]!.DeepClone();
                if (reply["durationSec"] != null) draft["durationSec"] = reply["durationSec"]!.DeepClone();
                if (reply["set"] is JsonObject setObj) draft["set"] = setObj.DeepClone();
                if (reply["entities"] is JsonArray entArr && entArr.Count > 0)
                    draft["entities"] = MergeEntitiesPreservingSpatial(draft["entities"] as JsonArray, entArr);
                return JsonSerializer.Deserialize<JsonElement>(draft.ToJsonString(), Stage3DOllamaHelper.WebJson);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // Fall through to deterministic architect synthesis below when Ollama is unreachable
        }

        SynthesizeFallbackSetAndEntities(draft, workspace, existingBlueprints, state);
        return JsonSerializer.Deserialize<JsonElement>(draft.ToJsonString(), Stage3DOllamaHelper.WebJson);
    }

    private static JsonArray MergeEntitiesPreservingSpatial(JsonArray? existing, JsonArray incoming)
    {
        if (existing == null || existing.Count == 0) return (JsonArray)incoming.DeepClone();
        var byId = existing.OfType<JsonObject>()
            .Where(o => o["id"]?.GetValue<string>() is { Length: > 0 })
            .ToDictionary(o => o["id"]!.GetValue<string>(), o => o, StringComparer.OrdinalIgnoreCase);

        var merged = new JsonArray();
        foreach (var node in incoming.OfType<JsonObject>())
        {
            var clone = (JsonObject)node.DeepClone();
            var id = clone["id"]?.GetValue<string>();
            if (id != null && byId.TryGetValue(id, out var prev))
            {
                if (clone["spatial"] == null && prev["spatial"] != null) clone["spatial"] = prev["spatial"]!.DeepClone();
                if (clone["initialPosition"] == null && prev["initialPosition"] != null) clone["initialPosition"] = prev["initialPosition"]!.DeepClone();
                if (clone["initialSurfaceEntityId"] == null && prev["initialSurfaceEntityId"] != null) clone["initialSurfaceEntityId"] = prev["initialSurfaceEntityId"]!.DeepClone();
            }
            merged.Add(clone);
        }
        return merged;
    }

    private static void SynthesizeFallbackSetAndEntities(
        JsonObject draft,
        SceneWorkspace workspace,
        IReadOnlyList<SceneSetBlueprint> blueprints,
        SceneStage3DState state)
    {
        var p = state.Input.Prompt ?? "";
        var lower = p.ToLowerInvariant();
        if (draft["set"] is not JsonObject)
        {
            if (blueprints.Count > 0)
            {
                var bp = blueprints[0];
                draft["set"] = JsonNode.Parse(JsonSerializer.Serialize(new
                {
                    locationEntityId = bp.LocationEntityId,
                    name = bp.Name,
                    environmentType = bp.EnvironmentType,
                    width = bp.WidthMeters,
                    depth = bp.DepthMeters,
                    height = bp.HeightMeters,
                    atmosphere = bp.Atmosphere,
                    openings = bp.Openings
                }, Stage3DOllamaHelper.WebJson));
            }
            else
            {
                bool outdoor = lower.Contains("street") || lower.Contains("park") || lower.Contains("outside") || lower.Contains("forest");
                draft["set"] = new JsonObject
                {
                    ["name"] = outdoor ? "Exterior Set" : "Studio Room",
                    ["environmentType"] = outdoor ? "ExteriorStreet" : "InteriorRoom",
                    ["width"] = outdoor ? 14.0 : 5.6,
                    ["depth"] = outdoor ? 14.0 : 6.0,
                    ["height"] = 3.2,
                    ["atmosphere"] = "cinematic"
                };
            }
        }

        if (draft["entities"] is not JsonArray arr || arr.Count == 0)
        {
            var entities = new JsonArray();
            foreach (var we in workspace.Entities.Where(e => e.Kind is "Character" or "Object"))
            {
                if (!lower.Contains(we.Name.ToLowerInvariant()) && workspace.Entities.Count > 3) continue;
                entities.Add(new JsonObject
                {
                    ["id"] = we.Id,
                    ["name"] = we.Name,
                    ["kind"] = we.Kind == "Character" ? "Character" : "Prop",
                    ["shape"] = we.Kind == "Character" ? "Mannequin" : InferFallbackShape(we.Name)
                });
            }
            if (!entities.OfType<JsonObject>().Any(e => e["kind"]?.GetValue<string>() == "Character"))
            {
                entities.Add(new JsonObject { ["id"] = "actor_1", ["name"] = lower.Contains("maya") ? "Maya" : "Protagonist", ["kind"] = "Character", ["shape"] = "Mannequin" });
            }
            if (lower.Contains("table") || lower.Contains("desk"))
                entities.Add(new JsonObject { ["id"] = "table_1", ["name"] = lower.Contains("desk") ? "Desk" : "Table", ["kind"] = "Furniture", ["shape"] = lower.Contains("desk") ? "Desk" : "Table" });
            if (lower.Contains("chair") || lower.Contains("sit"))
                entities.Add(new JsonObject { ["id"] = "chair_1", ["name"] = "Chair", ["kind"] = "Furniture", ["shape"] = "Chair" });
            if (lower.Contains("mug") || lower.Contains("coffee") || lower.Contains("cup"))
                entities.Add(new JsonObject { ["id"] = "mug_1", ["name"] = "Mug", ["kind"] = "Prop", ["shape"] = "Mug" });
            if (lower.Contains("sofa") || lower.Contains("couch"))
                entities.Add(new JsonObject { ["id"] = "sofa_1", ["name"] = "Sofa", ["kind"] = "Furniture", ["shape"] = "Sofa" });
            draft["entities"] = entities;
        }
    }

    private static string InferFallbackShape(string name)
    {
        var l = name.ToLowerInvariant();
        if (l.Contains("mug") || l.Contains("cup")) return "Mug";
        if (l.Contains("laptop")) return "Laptop";
        if (l.Contains("lamp")) return "Lamp";
        if (l.Contains("chair")) return "Chair";
        if (l.Contains("sofa") || l.Contains("couch")) return "Sofa";
        if (l.Contains("desk")) return "Desk";
        if (l.Contains("table")) return "Table";
        return "Box";
    }
}

public sealed class OllamaStage3DSpatialBlocker(IHttpClientFactory clients) : IStage3DSpatialBlocker
{
    private const string SystemPrompt = """
        You are the Spatial Blocking Agent in AGCTOR's 3D Stage Graph (scene-stage-3d).
        Your responsibility: place every entity accurately using structured relational constraints ("spatial") and choreograph timed character actions ("actionClips").
        NEVER leave tabletop props (mugs, laptops, lamps, bowls, bottles) on the floor — attach them with "spatial": { "relation": "OnSurface", "anchorEntityId": "<table_or_counter_id>", "surfaceU": 0.0, "surfaceV": 0.2 } and "initialSurfaceEntityId": "<table_or_counter_id>"!
        Place wall furniture with "spatial": { "relation": "AgainstWall", "wall": "North|South|East|West", "alongWallNormalized": 0.0, "wallGapMeters": 0.2 }.
        Place companion seating with "spatial": { "relation": "Beside", "anchorEntityId": "<table_id>", "side": "Left|Right|Front|Back", "distanceMeters": 0.15, "facingEntityId": "<table_id>" }.
        If 3D viewport grease-pencil annotations (pins / floor path arrows) are supplied, honor their exact entityId, worldPos, and waypoints via "placementHint": "explicit" + "initialPosition" or actionClip "targetPosition"!
        Supported actions: Idle, WalkTo, SneakTo, RunTo, JumpTo, FlyTo, GlideTo, DriveTo, TurnToward, Sit, PickUp, PlaceOn, Gesture, Reach, Fall.
        Return JSON: { "entities": [ { "id": string, "placementHint": string, "initialPosition": {"x":number,"y":number,"z":number}, "initialRotationY": number, "initialHolderEntityId": string|null, "initialSurfaceEntityId": string|null, "spatial": { "relation": "AgainstWall|OnSurface|Beside|AtRoomNormalized|CenterOfRoom", ... } } ], "actionClips": [ { "entityId": string, "startSec": number, "endSec": number, "promptSpan": string, "action": string, "targetEntityId": string|null, "targetPosition": {"x":number,"y":number,"z":number}|null, "heldObjectId": string|null, "destinationSurfaceId": string|null } ] }.
        """;

    public async Task<JsonElement> PlanBlockingAndActionsAsync(
        SceneWorkspace workspace,
        IReadOnlyList<SceneShotStaging> priorStagings,
        SceneStage3DState state,
        CancellationToken ct)
    {
        var draft = Stage3DOllamaHelper.CloneDraftOrDefault(state);
        var images = Stage3DOllamaHelper.ExtractImages(state.Input.ReferenceImages);
        var priorEnd = priorStagings.LastOrDefault();

        var context = JsonSerializer.Serialize(new
        {
            prompt = state.Input.Prompt,
            attempt = state.Attempt,
            guidance = state.GuidanceNote,
            annotations = state.Input.Annotations,
            criticIssuesToFix = state.LatestCritique?.ConcreteFixes ?? state.LatestCritique?.Issues,
            set = draft["set"],
            entities = draft["entities"],
            priorShotEndingTransforms = priorEnd?.EntityTransforms
        }, Stage3DOllamaHelper.WebJson);

        try
        {
            var reply = await Stage3DOllamaHelper.ChatJsonAsync(clients, state.Model, SystemPrompt, context, images, 120, ct);
            if (reply != null)
            {
                if (reply["entities"] is JsonArray incomingPlacements && draft["entities"] is JsonArray existingEntities)
                    ApplyPlacementUpdates(existingEntities, incomingPlacements);
                if (reply["actionClips"] is JsonArray clips)
                    draft["actionClips"] = clips.DeepClone();
                EnsureRelationalDefaults(draft);
                return JsonSerializer.Deserialize<JsonElement>(draft.ToJsonString(), Stage3DOllamaHelper.WebJson);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // Fall through to deterministic relational blocking below
        }

        EnsureRelationalDefaults(draft);
        return JsonSerializer.Deserialize<JsonElement>(draft.ToJsonString(), Stage3DOllamaHelper.WebJson);
    }

    private static void ApplyPlacementUpdates(JsonArray existingEntities, JsonArray incomingPlacements)
    {
        var byId = incomingPlacements.OfType<JsonObject>()
            .Where(o => o["id"]?.GetValue<string>() is { Length: > 0 })
            .ToDictionary(o => o["id"]!.GetValue<string>(), o => o, StringComparer.OrdinalIgnoreCase);

        foreach (var ent in existingEntities.OfType<JsonObject>())
        {
            var id = ent["id"]?.GetValue<string>();
            if (id == null || !byId.TryGetValue(id, out var patch)) continue;
            foreach (var key in new[] { "placementHint", "initialPosition", "initialRotationY", "initialHolderEntityId", "initialSurfaceEntityId", "spatial" })
            {
                if (patch[key] != null) ent[key] = patch[key]!.DeepClone();
            }
        }
    }

    private static void EnsureRelationalDefaults(JsonObject draft)
    {
        if (draft["entities"] is not JsonArray entities) return;
        string? primaryTableId = null;

        foreach (var ent in entities.OfType<JsonObject>())
        {
            var shape = ent["shape"]?.GetValue<string>() ?? "";
            if (shape is "Table" or "Desk" or "Counter" or "KitchenIsland")
            {
                primaryTableId ??= ent["id"]?.GetValue<string>();
                ent["spatial"] ??= new JsonObject
                {
                    ["relation"] = "AgainstWall",
                    ["wall"] = "North",
                    ["alongWallNormalized"] = 0.0,
                    ["wallGapMeters"] = shape is "Table" or "KitchenIsland" ? 0.55 : 0.18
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
                        ["distanceMeters"] = 0.14,
                        ["facingEntityId"] = primaryTableId
                    };
                }
                else if (shape is "Mug" or "Laptop" or "Lamp" or "Bottle" or "Bowl" &&
                         ent["spatial"] == null &&
                         ent["initialSurfaceEntityId"] == null &&
                         ent["initialHolderEntityId"] == null)
                {
                    ent["initialSurfaceEntityId"] = primaryTableId;
                    ent["spatial"] = new JsonObject
                    {
                        ["relation"] = "OnSurface",
                        ["anchorEntityId"] = primaryTableId,
                        ["surfaceU"] = 0.0,
                        ["surfaceV"] = 0.22
                    };
                }
            }
        }

        if (draft["actionClips"] is not JsonArray clips || clips.Count == 0)
        {
            var actorId = entities.OfType<JsonObject>()
                .FirstOrDefault(e => e["kind"]?.GetValue<string>() == "Character")?["id"]?.GetValue<string>();
            double dur = draft["durationSec"]?.GetValue<double>() ?? 10.0;
            var fallbackClips = new JsonArray();
            if (actorId != null && primaryTableId != null)
            {
                fallbackClips.Add(new JsonObject
                {
                    ["entityId"] = actorId,
                    ["startSec"] = 0.0,
                    ["endSec"] = Math.Round(dur * 0.5, 1),
                    ["promptSpan"] = "walks toward table",
                    ["action"] = "WalkTo",
                    ["targetEntityId"] = primaryTableId
                });
                var chairId = entities.OfType<JsonObject>().FirstOrDefault(e => e["shape"]?.GetValue<string>() == "Chair")?["id"]?.GetValue<string>();
                if (chairId != null)
                {
                    fallbackClips.Add(new JsonObject
                    {
                        ["entityId"] = actorId,
                        ["startSec"] = Math.Round(dur * 0.5, 1),
                        ["endSec"] = dur,
                        ["promptSpan"] = "sits in chair",
                        ["action"] = "Sit",
                        ["targetEntityId"] = chairId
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
        You are the Cinematographer Agent in AGCTOR's 3D Stage Graph (scene-stage-3d).
        Your responsibility: design accurate 6-DOF camera shots ("shots") matching the creator's prompt, reference images, and critic feedback.
        Key capabilities:
        - "framingMode":
          * "ArchitecturalLock" — symmetrical dead-on room composition (azimuth 0°) matching a room/layout reference image while actors enter or cross the frame!
          * "ScreenSpaceCompose" — places targetEntityId at exact rule-of-thirds screen coordinates ("targetScreenU": 0.33 or 0.67, "targetScreenV": 0.38).
          * "SubjectTrack" — follows targetEntityId smoothly.
          * "TwoPointSpline" — interpolates explicit 3D camera keyframes ("explicitStartPos", "explicitStartLookAt", "explicitEndPos", "explicitEndLookAt").
        - "shotSize": EWS | WS | MS | MCU | CU | ECU | OTS | POV | TwoShot
        - "angle": EyeLevel | LowAngle | HighAngle | DutchTilt | Overhead (plus optional "pitchOffsetDeg": negative looks up, positive looks down)
        - "movement": Static | DollyIn | DollyOut | TruckLeft | TruckRight | OrbitLeft | OrbitRight | CraneUp | CraneDown | Follow | WhipPan | DollyZoom | Handheld
        - Fine controls: "lensMm" (18..135), "distanceMultiplier" (0.5..2.4), "azimuthOffsetDeg" (-180..180), "heightOffsetMeters" (-1.2..2.5).
        Ensure shots cover [0, durationSec] continuously without gaps!
        Return JSON: { "shots": [ { "id": string, "startSec": number, "endSec": number, "promptSpan": string, "shotSize": string, "angle": string, "movement": string, "framingMode": string, "lensMm": number, "targetEntityId": string|null, "distanceMultiplier": number, "azimuthOffsetDeg": number, "heightOffsetMeters": number, "pitchOffsetDeg": number|null, "targetScreenU": number|null, "targetScreenV": number|null } ] }.
        """;

    public async Task<JsonElement> PlanCinematographyAsync(
        SceneWorkspace workspace,
        IReadOnlyList<SceneShotStaging> priorStagings,
        SceneStage3DState state,
        CancellationToken ct)
    {
        var draft = Stage3DOllamaHelper.CloneDraftOrDefault(state);
        var images = Stage3DOllamaHelper.ExtractImages(state.Input.ReferenceImages);
        var priorCam = priorStagings.LastOrDefault()?.CameraShots.LastOrDefault();

        var context = JsonSerializer.Serialize(new
        {
            prompt = state.Input.Prompt,
            durationSec = draft["durationSec"],
            attempt = state.Attempt,
            guidance = state.GuidanceNote,
            annotations = state.Input.Annotations,
            criticCameraFixes = state.LatestCritique?.ConcreteFixes ?? state.LatestCritique?.Issues,
            set = draft["set"],
            entities = draft["entities"],
            actionClips = draft["actionClips"],
            currentShots = draft["shots"],
            priorShotEndingCamera = priorCam,
            latestTelemetryShots = state.LatestDiagnostics is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("shots", out var s) ? s : (JsonElement?)null
        }, Stage3DOllamaHelper.WebJson);

        try
        {
            var reply = await Stage3DOllamaHelper.ChatJsonAsync(clients, state.Model, SystemPrompt, context, images, 120, ct);
            if (reply?["shots"] is JsonArray shots && shots.Count > 0)
            {
                draft["shots"] = shots.DeepClone();
                return JsonSerializer.Deserialize<JsonElement>(draft.ToJsonString(), Stage3DOllamaHelper.WebJson);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch
        {
            // Fall through to deterministic cinematography fallback below
        }

        if (draft["shots"] is not JsonArray existing || existing.Count == 0)
        {
            double dur = draft["durationSec"]?.GetValue<double>() ?? 10.0;
            var actorId = (draft["entities"] as JsonArray)?.OfType<JsonObject>()
                .FirstOrDefault(e => e["kind"]?.GetValue<string>() == "Character")?["id"]?.GetValue<string>();
            bool hasLayoutRef = state.Input.ReferenceImages?.Any(r => string.Equals(r.Role, "Layout", StringComparison.OrdinalIgnoreCase)) == true ||
                                (state.Input.Prompt?.Contains("reference", StringComparison.OrdinalIgnoreCase) == true);

            draft["shots"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "shot_1",
                    ["startSec"] = 0.0,
                    ["endSec"] = dur,
                    ["promptSpan"] = "establishing dolly-in",
                    ["shotSize"] = "WS",
                    ["angle"] = state.Input.Prompt?.Contains("low angle", StringComparison.OrdinalIgnoreCase) == true ? "LowAngle" : "EyeLevel",
                    ["movement"] = "DollyIn",
                    ["framingMode"] = hasLayoutRef ? "ArchitecturalLock" : "SubjectTrack",
                    ["lensMm"] = 28.0,
                    ["targetEntityId"] = actorId
                }
            };
        }

        return JsonSerializer.Deserialize<JsonElement>(draft.ToJsonString(), Stage3DOllamaHelper.WebJson);
    }
}

public sealed class OllamaStage3DVisionCritic(IHttpClientFactory clients) : IStage3DVisionCritic
{
    private const string CriticSystemPrompt = """
        You are the 3D Vision Critic in AGCTOR's 3D Stage Graph (scene-stage-3d).
        You inspect THREE sources of evidence for the compiled 3D stage:
        1. Creator reference images (if provided)
        2. Rendered 3D viewport frames (Camera Perspective Clay frames + Top-Down Orthographic Blueprint floorplan with grid & camera wedge, if attached)
        3. Deterministic 3D Frustum & Contact Telemetry JSON (exact entity positions, surface contacts, camera pitch/azimuth/lens, screen-space [u,v] projections, and physics/occlusion issues).
        Evaluate whether object placement, surface contacts, room proportions, camera angle, framing, and camera movement accurately match the prompt and reference images.
        If any issue exists, set "passed": false, choose the single primary "targetAgent" responsible ("Set & Asset Architect" for room dimensions/openings/missing props/shapes, "Spatial Blocking agent" for object positions/surfaces/actor paths, or "Cinematographer" for camera angle/framingMode/lens/distance/movement), and provide specific numeric/relational "concreteFixes".
        Return JSON: { "passed": boolean, "score": integer (0..100), "targetAgent": "Set & Asset Architect"|"Spatial Blocking agent"|"Cinematographer", "summary": string, "issues": [string], "concreteFixes": [string], "rootCauseExplanation": string }.
        """;

    public async Task<Stage3DCritiqueReport> EvaluateAsync(
        SceneStage3DState state,
        Cynelo3DDiagnosticBundle bundle,
        CancellationToken ct)
    {
        // 1. Extract deterministic physics/frustum issues first
        var detIssues = new List<(string Severity, string TargetAgent, string Message)>();
        int detScore = 92;

        if (bundle.Diagnostics.ValueKind == JsonValueKind.Object)
        {
            if (bundle.Diagnostics.TryGetProperty("qualityScore", out var qs) && qs.ValueKind == JsonValueKind.Number)
                detScore = qs.GetInt32();
            if (bundle.Diagnostics.TryGetProperty("issues", out var issArr) && issArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in issArr.EnumerateArray())
                {
                    var sev = item.TryGetProperty("severity", out var sv) ? sv.GetString() ?? "warning" : "warning";
                    var target = item.TryGetProperty("targetAgent", out var ta) ? ta.GetString() ?? "Spatial Blocking agent" : "Spatial Blocking agent";
                    var msg = item.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                    if (!string.IsNullOrWhiteSpace(msg))
                        detIssues.Add((sev, target, msg));
                }
            }
        }

        // 2. Assemble multimodal image evidence: Creator Refs + Top-Down Blueprint + Clay Perspective Shots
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
            var reply = await Stage3DOllamaHelper.ChatJsonAsync(clients, state.Model, CriticSystemPrompt, evidenceContext, allImages, 120, ct);
            if (reply != null)
            {
                bool llmPassed = reply["passed"]?.GetValue<bool>() ?? (detIssues.Count == 0);
                int llmScore = Math.Clamp(reply["score"]?.GetValue<int>() ?? detScore, 0, 100);
                string target = NormalizeTargetAgent(reply["targetAgent"]?.GetValue<string>());
                var issues = reply["issues"] is JsonArray ia
                    ? ia.Select(x => x?.GetValue<string>() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : [];
                var fixes = reply["concreteFixes"] is JsonArray fa
                    ? fa.Select(x => x?.GetValue<string>() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : [];

                // Never pass silently if deterministic frustum/physics errors exist!
                foreach (var (sev, detTarget, msg) in detIssues)
                {
                    if (!issues.Any(i => i.Contains(msg[..Math.Min(24, msg.Length)], StringComparison.OrdinalIgnoreCase)))
                        issues.Add(msg);
                    if (sev == "error")
                    {
                        llmPassed = false;
                        llmScore = Math.Min(llmScore, 68);
                        target = NormalizeTargetAgent(detTarget);
                    }
                }

                if (issues.Count > 0 && !llmPassed && fixes.Count == 0)
                    fixes.AddRange(issues);

                var summary = reply["summary"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(summary))
                    summary = llmPassed ? "3D layout, surface contacts, and camera framing verified." : issues.FirstOrDefault() ?? "3D stage needs refinement.";

                return new Stage3DCritiqueReport(
                    Passed: llmPassed,
                    Score: Math.Min(detScore, llmScore),
                    TargetAgent: target,
                    Summary: summary!,
                    Issues: issues,
                    ConcreteFixes: fixes,
                    RootCauseExplanation: reply["rootCauseExplanation"]?.GetValue<string>(),
                    ModelUsed: OllamaRuntimeConfiguration.GetVisionModel());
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
        var issueStrings = detIssues.Select(i => i.Message).ToList();
        return new Stage3DCritiqueReport(
            Passed: detPassed,
            Score: detScore,
            TargetAgent: primaryTarget,
            Summary: detPassed
                ? "Deterministic spatial contact and camera frustum checks passed."
                : issueStrings.FirstOrDefault() ?? "Spatial or camera framing constraints require adjustment.",
            Issues: issueStrings,
            ConcreteFixes: issueStrings,
            RootCauseExplanation: detPassed ? null : string.Join(" ", issueStrings.Take(2)),
            ModelUsed: "deterministic-frustum-telemetry");
    }

    public async Task<string> ExplainThreeAttemptFailureAsync(SceneStage3DState state, CancellationToken ct)
    {
        var best = state.BestCandidate;
        var lastIssues = state.LatestCritique?.Issues ?? [];
        var rootHint = state.LatestCritique?.RootCauseExplanation;

        var fallbackExplanation = BuildConciseFallbackExplanation(state, best, lastIssues, rootHint);

        try
        {
            const string explainSystem = """
                Summarize in 2 short, plain-English sentences WHY the 3D agents could not satisfy every constraint after 3 attempts,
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

            var reply = await Stage3DOllamaHelper.ChatJsonAsync(clients, state.Model, explainSystem, payload, null, 30, ct);
            var text = reply?["explanation"]?.GetValue<string>()?.Trim();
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
        return $"Paused after {state.MaxAutoIterations} auto-refinement attempts: {coreReason}{bestNote}";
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
}
