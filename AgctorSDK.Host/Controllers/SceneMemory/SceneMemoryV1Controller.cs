using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Host.Models.SceneMemory;
using AgctorSDK.Host.Services;
using AgctorSDK.Host.Services.VideoWorkflow;
using Microsoft.AspNetCore.Mvc;

namespace AgctorSDK.Host.Controllers.SceneMemory;

/// <summary>Scene Memory integration API. Independent of the dashboard, test agents and other AGCTOR APIs.</summary>
[ApiController]
[ApiExplorerSettings(GroupName = "scene-memory-v1")]
[Route("api/scene-memory/v1")]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
[ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
public sealed class SceneMemoryV1Controller(ISceneMemoryStore store, ScenePromptService prompts) : ControllerBase
{
    /// <summary>Discover the supported integration contract and its current persistence limits.</summary>
    [HttpGet("capabilities")]
    [ProducesResponseType(typeof(SceneMemoryCapabilitiesResponse), StatusCodes.Status200OK)]
    public ActionResult<SceneMemoryCapabilitiesResponse> Capabilities() => new SceneMemoryCapabilitiesResponse("1",
        ["Character", "Object", "Location"], false, 20,
        ["studio-instances", "explicit-entity-linking", "studio-version-checks", "studio-link-management", "character-anatomy", "prompt-preview", "preview-edit", "idempotent-apply", "shot-timeline", "continuity-context", "approved-shot-video-prompt", "shot-design-snapshots", "video-prompt-rewrite", "latest-linked-designs", "shot-deletion", "timed-events", "timed-event-search", "sampled-boundary-observations", "video-cue-analysis", "director-audio", "shot-prompt-edit", "ai-fix"]);

    /// <summary>List connected stories in one external application/project namespace. The caller must authorize that namespace.</summary>
    [HttpGet("workspaces")]
    [ProducesResponseType(typeof(SceneMemoryWorkspaceResponse[]), StatusCodes.Status200OK)]
    public Task<ActionResult<SceneMemoryWorkspaceResponse[]>> List([FromQuery] string application, [FromQuery] string projectId, CancellationToken ct) => Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(application) || application.Length > 100 || string.IsNullOrWhiteSpace(projectId) || projectId.Length > 200)
            throw new ArgumentException("Application and projectId are required.");
        return (await store.ListAsync(ct)).Where(w => w.Connection?.Application == application && w.Connection.ProjectId == projectId)
            .Select(SceneMemoryApiProjection.Workspace).ToArray();
    });

    /// <summary>Idempotently connect an external project/story. Repeating the same identity returns the same workspace.</summary>
    [HttpPost("workspaces/connect")]
    [ProducesResponseType(typeof(SceneMemoryWorkspaceResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<SceneMemoryWorkspaceResponse>> Connect(ConnectStoryRequest body, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Workspace(await store.ConnectAsync(body.Name, new(body.Application, body.ProjectId, body.StoryId), body.WorkspaceId, ct)));

    [HttpGet("workspaces/{workspaceId}/boundaries")]
    public Task<ActionResult<IReadOnlyList<SceneBoundaryObservation>>> Boundaries(string workspaceId, [FromQuery] string? shotId, [FromQuery] string? renderKey, CancellationToken ct) =>
        Run(async () => await store.ReadBoundariesAsync(workspaceId, shotId, renderKey, ct));

    /// <summary>Read identities, Studio bindings and the revision used to detect stale previews.</summary>
    [HttpGet("workspaces/{workspaceId}")]
    [ProducesResponseType(typeof(SceneMemoryWorkspaceResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<SceneMemoryWorkspaceResponse>> Get(string workspaceId, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Workspace(await store.GetAsync(workspaceId, ct)));

    /// <summary>Upsert a Character/Object/Location Studio instance. Supply entityId to link a discovered entity explicitly.</summary>
    /// <remarks>Defaults are design metadata, not state mutations. Same-version identical retries are safe. Stale or conflicting versions return 409.</remarks>
    [HttpPut("workspaces/{workspaceId}/studio-entities/{instanceKey}")]
    [ProducesResponseType(typeof(SceneMemoryWorkspaceResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<SceneMemoryWorkspaceResponse>> Sync(string workspaceId, string instanceKey, SyncStudioRequest body, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Workspace(await store.SyncStudioAsync(workspaceId, instanceKey,
            new(body.AssetId, body.Version, body.Name, body.Kind, body.Defaults, body.EntityId), ct)));

    /// <summary>Atomically change or unlink the design on an existing scene entity. A null design unlinks; scene identity and history remain intact.</summary>
    [HttpPut("workspaces/{workspaceId}/entities/{entityId}/studio-link")]
    [ProducesResponseType(typeof(SceneMemoryWorkspaceResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<SceneMemoryWorkspaceResponse>> ChangeDesign(string workspaceId, string entityId, ChangeSceneDesignRequest body, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Workspace(await store.ChangeStudioLinkAsync(workspaceId, entityId, body.ExpectedRevision, body.InstanceKey,
            body.Design is { } d ? new(d.AssetId, d.Version, d.Name, d.Kind, d.Defaults, d.EntityId) : null, ct)));

    [HttpPut("workspaces/{workspaceId}/entities/{entityId}/anatomy")]
    public Task<ActionResult<SceneMemoryWorkspaceResponse>> Anatomy(string workspaceId, string entityId,
        SaveCharacterAnatomyRequest body, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Workspace(await store.SaveCharacterAnatomyAsync(workspaceId, entityId,
            body.ExpectedRevision, body.Anatomy, ct)));

    /// <summary>Interpret a prompt without saving story state. This request can take several minutes.</summary>
    [HttpPost("workspaces/{workspaceId}/previews")]
    [ProducesResponseType(typeof(SceneMemoryPreviewResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<SceneMemoryPreviewResponse>> Preview(string workspaceId, InterpretSceneRequest body, CancellationToken ct) => Run(async () =>
    {
        if (body.ExpectedRevision != null && ScenePromptReducer.Revision(await store.GetAsync(workspaceId, ct)) != body.ExpectedRevision)
            throw new InvalidOperationException("Story continuity changed. Refresh it and preview the prompt again. No changes were saved.");
        var review = await prompts.PreviewAsync(workspaceId, body.Prompt, body.ShotName, body.Model,
            body.SceneName, body.DurationSeconds, ct);
        if (body.ExpectedRevision != null && review.Preview.Revision != body.ExpectedRevision)
            throw new InvalidOperationException("Story continuity changed. Refresh it and preview the prompt again. No changes were saved.");
        return SceneMemoryApiProjection.Preview(review);
    });

    /// <summary>Validate human corrections to an unexpired preview. Story state remains unchanged.</summary>
    [HttpPut("workspaces/{workspaceId}/previews/{previewId}")]
    [ProducesResponseType(typeof(SceneMemoryPreviewResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<SceneMemoryPreviewResponse>> Edit(string workspaceId, string previewId, EditScenePreviewRequest body, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Preview(await prompts.EditAsync(workspaceId, previewId, body.Extraction, ct)));

    /// <summary>Atomically apply a reviewed preview. Retrying an applied preview does not duplicate history.</summary>
    [HttpPost("workspaces/{workspaceId}/previews/{previewId}/apply")]
    [ProducesResponseType(typeof(SceneMemoryWorkspaceResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<SceneMemoryWorkspaceResponse>> Apply(string workspaceId, string previewId, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Workspace(await prompts.ApplyAsync(workspaceId, previewId, ct)));

    /// <summary>Get ordered shots, before/after changes, story moments and per-shot state snapshots for your own UI.</summary>
    [HttpGet("workspaces/{workspaceId}/timeline")]
    [ProducesResponseType(typeof(SceneTimelineResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<SceneTimelineResponse>> Timeline(string workspaceId, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Timeline(await store.GetAsync(workspaceId, ct)));

    /// <summary>Delete one shot and its continuity changes. Other shot actions and design links are preserved.</summary>
    [HttpDelete("workspaces/{workspaceId}/shots/{shotId}")]
    public Task<ActionResult<SceneTimelineResponse>> DeleteShot(string workspaceId, string shotId,
        [FromBody] PrepareSceneVideoRequest body, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Timeline(await store.DeleteShotAsync(workspaceId, shotId, body.ExpectedRevision, ct)));

    /// <summary>Inspect the saved state and design references used for the next shot.</summary>
    [HttpGet("workspaces/{workspaceId}/context")]
    public Task<ActionResult<SceneContinuityResponse>> Context(string workspaceId, CancellationToken ct) => Run(async () =>
        SceneVideoPromptBuilder.Context(await store.GetAsync(workspaceId, ct)));

    /// <summary>Prepare a video composer draft from an applied shot, without a model call or state mutation.</summary>
    [HttpPost("workspaces/{workspaceId}/shots/{shotId}/video-prompt")]
    public Task<ActionResult<SceneVideoPromptResponse>> VideoPrompt(string workspaceId, string shotId, PrepareSceneVideoRequest body, CancellationToken ct) => Run(async () =>
        SceneVideoPromptBuilder.Prepare(await store.GetAsync(workspaceId, ct), shotId, body.ExpectedRevision,
            body.FilmPrefixShotIds, body.ProtectForeground));

    /// <summary>Simulate Cynelo H3 prompt formatting without invoking a video model or changing the story.</summary>
    [HttpPost("workspaces/{workspaceId}/shots/{shotId}/video-prompt/simulate")]
    public Task<ActionResult<SceneVideoPromptSimulationResponse>> SimulateVideoPrompt(string workspaceId, string shotId, SimulateSceneVideoRequest body, CancellationToken ct) => Run(async () =>
        CyneloH3PromptSimulation.Prepare(SceneVideoPromptBuilder.Prepare(await store.GetAsync(workspaceId, ct), shotId, body.ExpectedRevision), body));

    /// <summary>Installed chat models suitable for creative prompt editing.</summary>
    [HttpGet("prompt-models")]
    public Task<ActionResult<string[]>> PromptModels([FromServices] Services.Models.ModelCapabilitiesService models, CancellationToken ct) =>
        Run(async () => (await models.ListAsync(ct)).Where(m => m.Completion).Select(m => m.Name).ToArray());

    /// <summary>Suggest a creative edit for one video attempt. Does not change the shot or its designs.</summary>
    [HttpPost("workspaces/{workspaceId}/shots/{shotId}/video-prompt/rewrite")]
    public Task<ActionResult<RewriteVideoPromptResponse>> RewriteVideoPrompt(string workspaceId, string shotId,
        RewriteSceneVideoRequest body, [FromServices] IHttpClientFactory clients, CancellationToken ct) => Run(async () =>
    {
        SceneVideoPromptBuilder.Prepare(await store.GetAsync(workspaceId, ct), shotId, body.ExpectedRevision);
        using var http = clients.CreateClient(OllamaScenePromptInterpreter.ClientName);
        var suggestion = await SceneVideoPromptRewrite.RewriteAsync(new(body.Prompt, body.Instruction, body.Model), http, ct);
        // Do not return a suggestion based on a shot that changed while the model was working.
        SceneVideoPromptBuilder.Prepare(await store.GetAsync(workspaceId, ct), shotId, body.ExpectedRevision);
        return suggestion;
    }, "Ollama took too long to revise the prompt. Try a smaller edit or another model. Your prompt is unchanged.");

    /// <summary>Compare saved shot designs with the current story bindings.</summary>
    [HttpGet("workspaces/{workspaceId}/shots/{shotId}/designs")]
    public Task<ActionResult<SceneShotDesignReview>> ShotDesigns(string workspaceId, string shotId, CancellationToken ct) => Run(async () =>
        SceneShotDesigns.Review(await store.GetAsync(workspaceId, ct), shotId));

    /// <summary>Pin current story designs to this shot only. Facts and other shots stay intact.</summary>
    [HttpPut("workspaces/{workspaceId}/shots/{shotId}/designs")]
    public Task<ActionResult<SceneTimelineResponse>> PinDesigns(string workspaceId, string shotId, PrepareSceneVideoRequest body, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Timeline(await store.PinShotDesignsAsync(workspaceId, shotId, body.ExpectedRevision, ct)));

    /// <summary>Search shot-local events by text, entity, kind, take and overlapping time range.</summary>
    [HttpPost("workspaces/{workspaceId}/events/search")]
    public Task<ActionResult<SceneTimedEventResult>> SearchEvents(string workspaceId, SceneTimedEventQuery body, CancellationToken ct) => Run(async () =>
        SceneTimedEvents.Query(await store.GetAsync(workspaceId, ct), body));

    [HttpPut("workspaces/{workspaceId}/shots/{shotId}/events/{eventId}")]
    public Task<ActionResult<SceneTimelineResponse>> SaveEvent(string workspaceId, string shotId, string eventId, SaveSceneTimedEventRequest body, CancellationToken ct) => Run(async () => {
        if (body.Event == null || body.Event.Id != eventId) throw new ArgumentException("Event ID must match the selected event.");
        return SceneMemoryApiProjection.Timeline(await store.SaveTimedEventAsync(workspaceId, shotId, body.ExpectedRevision, body.Event, ct));
    });

    [HttpDelete("workspaces/{workspaceId}/shots/{shotId}/events/{eventId}")]
    public Task<ActionResult<SceneTimelineResponse>> DeleteEvent(string workspaceId, string shotId, string eventId, PrepareSceneVideoRequest body, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Timeline(await store.DeleteTimedEventAsync(workspaceId, shotId, eventId, body.ExpectedRevision, ct)));

    /// <summary>Update a shot's saved script/prompt text in Scene Memory after a revision check.</summary>
    [HttpPut("workspaces/{workspaceId}/shots/{shotId}/prompt")]
    [ProducesResponseType(typeof(SceneTimelineResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<SceneTimelineResponse>> UpdateShotPrompt(string workspaceId, string shotId, UpdateShotPromptRequest body, CancellationToken ct) => Run(async () =>
        SceneMemoryApiProjection.Timeline(await store.UpdateShotPromptAsync(workspaceId, shotId, body.ExpectedRevision, body.Prompt, ct)));

    /// <summary>Interpret a creator's natural-language fix prompt into a reviewable Scene Memory, audio, and video plan.</summary>
    [HttpPost("workspaces/{workspaceId}/ai-fix/plan")]
    [ProducesResponseType(typeof(AiFixPlanResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<AiFixPlanResponse>> PlanAiFix(
        string workspaceId,
        AiFixPlanRequest body,
        [FromServices] IHttpClientFactory? clients = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var workspace = await store.GetAsync(workspaceId, ct);
        var defaultModel = AgctorSDK.Core.Ollama.OllamaRuntimeConfiguration.GetDefaultModel();
        return await SceneAiFixPlanner.PlanAsync(workspace, body, clients, defaultModel, ct);
    }, "AI Fix planning timed out. No changes were saved.");

    /// <summary>Inspects timestamped clip frames and optional measured speech to persist timed dialogue and SFX events in Scene Memory.</summary>
    [HttpPost("workspaces/{workspaceId}/shots/{shotId}/analyze-cues")]
    public Task<ActionResult<AnalyzeShotCuesResponse>> AnalyzeCues(
        string workspaceId,
        string shotId,
        AnalyzeShotCuesRequest body,
        [FromServices] ISceneVideoCritic? critic = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var workspace = await store.GetAsync(workspaceId, ct);
        if (ScenePromptReducer.Revision(workspace) != body.ExpectedRevision)
            throw new InvalidOperationException("Scene Memory changed. Refresh and review before analyzing cues.");
        var shot = workspace.Prompts?.SingleOrDefault(p => p.Id == shotId)
            ?? throw new KeyNotFoundException("Shot not found in this story.");

        var audioHints = body.CueFrames.AudioEvents?
            .Where(h => double.IsFinite(h.StartSeconds) && double.IsFinite(h.EndSeconds) && h.EndSeconds > h.StartSeconds && h.StartSeconds >= 0)
            .Select(h => new SceneCueTimeHint(h.StartSeconds, h.EndSeconds, double.IsFinite(h.Strength) ? Math.Clamp(h.Strength, 0.1, 1.0) : 0.8))
            .OrderBy(h => h.StartSeconds)
            .ToArray();
        var motionHints = body.CueFrames.VisualMotionWindows?
            .Where(h => double.IsFinite(h.StartSeconds) && double.IsFinite(h.EndSeconds) && h.EndSeconds > h.StartSeconds && h.StartSeconds >= 0)
            .Select(h => new SceneCueTimeHint(h.StartSeconds, h.EndSeconds, double.IsFinite(h.Strength) ? Math.Clamp(h.Strength, 0.1, 1.0) : 0.7))
            .OrderBy(h => h.StartSeconds)
            .ToArray();
        var cueFrames = new SceneCueFrames(body.CueFrames.Frames, body.CueFrames.Seconds, body.CueFrames.DurationSeconds, audioHints, motionHints);
        if (cueFrames.Frames.Count < 2 || cueFrames.Seconds.Count != cueFrames.Frames.Count)
            throw new ArgumentException("At least two timestamped frames are required to analyze clip timing.");

        var sfxHint = body.ExpectedSfx is { Count: > 0 }
            ? "\nSound / action cues to locate timestamps for: " + string.Join("; ", body.ExpectedSfx.Where(s => !string.IsNullOrWhiteSpace(s)).Take(6))
            : "";
        var expectedDialogue = SceneNativeSpeech.Script(shot, body.ExpectedDialogue, body.TakeId);
        var promptContext = shot.Prompt + sfxHint;

        var report = critic != null
            ? await critic.InspectCuesAsync(promptContext, cueFrames, string.IsNullOrWhiteSpace(expectedDialogue) ? null : expectedDialogue, ct)
            : new SceneVisualCueReport([], "Visual critic unavailable.");

        var takeId = string.IsNullOrWhiteSpace(body.TakeId) ? null : body.TakeId.Trim();
        var status = takeId != null ? "confirmed" : "planned";
        var maxSec = status == "planned"
            ? (double)(SceneShotDuration.Resolve(shot.DurationSeconds, shot.Prompt) ?? cueFrames.DurationSeconds)
            : cueFrames.DurationSeconds;
        var scopeKey = takeId ?? "plan";

        var knownIds = (shot.DesignSnapshots?.Select(e => e.Id) ?? shot.KnownEntityIds
            ?? workspace.Entities.Where(e => e.CreatedAtSequence == null || e.CreatedAtSequence <= shot.LastSequence).Select(e => e.Id)).ToHashSet();
        var characters = workspace.Entities
            .Where(e => knownIds.Contains(e.Id) && string.Equals(e.Kind, "Character", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        string[] MatchEntities(string? textHint, bool preferCharacter)
        {
            var matched = new List<string>();
            var pool = preferCharacter ? characters : workspace.Entities.Where(e => knownIds.Contains(e.Id)).ToArray();
            if (!string.IsNullOrWhiteSpace(textHint))
            {
                foreach (var ent in pool)
                {
                    if (textHint.Contains(ent.Name, StringComparison.OrdinalIgnoreCase))
                        matched.Add(ent.Id);
                }
                if (matched.Count == 0 && preferCharacter)
                {
                    foreach (var ent in characters)
                    {
                        var tokens = ent.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                            .Where(t => t.Length >= 3 && t is not ("the" or "little" or "young" or "old"));
                        if (tokens.Any(t => textHint.Contains(t, StringComparison.OrdinalIgnoreCase)))
                            matched.Add(ent.Id);
                    }
                }
            }
            if (matched.Count == 0 && preferCharacter && characters.Length == 1)
                matched.Add(characters[0].Id);
            return matched.Distinct().Take(4).ToArray();
        }

        SceneTimeRange ClampRange(double startSec, double endSec)
        {
            var safeMax = Math.Max(0.5, maxSec);
            var s = Math.Clamp(startSec, 0, safeMax - 0.25);
            var e = Math.Clamp(Math.Max(s + 0.25, endSec), s + 0.25, safeMax);
            return new SceneTimeRange((long)Math.Round(s * 1000.0), (long)Math.Round(e * 1000.0));
        }

        var savedDialogue = 0;
        var savedSfx = 0;

        // 1. Save dialogue timing (prefer matching measured Whisper speech when verbatim, else Vision lip-sync, else measured Whisper onset).
        if (!string.IsNullOrWhiteSpace(expectedDialogue))
        {
            var lipCues = report.Cues.Where(c => c.Kind == "lip-sync").OrderBy(c => c.StartSeconds).ToArray();
            var hasWhisper = body.MeasuredSpeechStartSeconds is { } ws && body.MeasuredSpeechEndSeconds is { } we && we > ws;
            var whisperMatches = hasWhisper && !string.IsNullOrWhiteSpace(body.MeasuredSpeechTranscript)
                && SceneNativeSpeech.Matches(expectedDialogue, body.MeasuredSpeechTranscript);

            SceneTimeRange? chosenTiming = null;
            string? subjectHint = null;
            string desc = "Observed lip-sync dialogue window";
            if (whisperMatches)
            {
                chosenTiming = ClampRange(body.MeasuredSpeechStartSeconds!.Value, body.MeasuredSpeechEndSeconds!.Value);
                desc = "Verified spoken line timing";
            }
            else if (lipCues.Length > 0)
            {
                var first = lipCues[0];
                var last = lipCues[^1];
                chosenTiming = ClampRange(first.StartSeconds, last.EndSeconds);
                subjectHint = $"{first.Subject} {first.Description}";
                desc = string.IsNullOrWhiteSpace(first.Description) ? "Observed lip-sync dialogue window" : first.Description;
            }
            else if (hasWhisper)
            {
                chosenTiming = ClampRange(body.MeasuredSpeechStartSeconds!.Value, body.MeasuredSpeechEndSeconds!.Value);
                desc = "Measured speech window";
            }

            if (chosenTiming != null && !(shot.TimedEvents ?? []).Any(e => e.Protected && e.Id == $"cue-auto-dlg-{scopeKey}"))
            {
                var entityIds = MatchEntities($"{subjectHint} {shot.Prompt}", preferCharacter: true);
                var ev = new SceneTimedEvent(
                    Id: $"cue-auto-dlg-{scopeKey}",
                    Kind: "dialogue",
                    Description: desc.Length > 400 ? desc[..400] : desc,
                    Timing: chosenTiming,
                    EntityIds: entityIds,
                    Status: status,
                    TakeId: takeId,
                    Dialogue: expectedDialogue.Length > 4000 ? expectedDialogue[..4000] : expectedDialogue);
                workspace = await store.SaveTimedEventAsync(workspaceId, shotId, ScenePromptReducer.Revision(workspace), ev, ct);
                savedDialogue++;
            }
        }

        // 2. Remove stale auto-detected SFX events for this scope, then save refined discrete SFX / action-hit cues.
        var staleAutoSfxIds = (shot.TimedEvents ?? [])
            .Where(e => string.Equals(e.Kind, "sound", StringComparison.OrdinalIgnoreCase)
                && e.Id.StartsWith($"cue-auto-sfx-{scopeKey}-", StringComparison.Ordinal))
            .Select(e => e.Id)
            .ToArray();
        foreach (var oldId in staleAutoSfxIds)
            workspace = await store.DeleteTimedEventAsync(workspaceId, shotId, oldId, ScenePromptReducer.Revision(workspace), ct);

        bool IsSpanningAmbience(double startSec, double endSec) =>
            maxSec > 2.0 && startSec <= 0.6 && (endSec - startSec) >= maxSec * 0.72;

        static bool OverlapsOrNear(double s1, double e1, double s2, double e2, double tolSec) =>
            Math.Min(e1 + tolSec, e2 + tolSec) > Math.Max(s1 - tolSec, s2 - tolSec);

        var candidateBursts = (audioHints ?? [])
            .Select(a => (a.StartSeconds, a.EndSeconds, Weight: a.Strength + 0.25))
            .Concat((motionHints ?? []).Select(m => (m.StartSeconds, m.EndSeconds, Weight: m.Strength)))
            .Where(b => !IsSpanningAmbience(b.StartSeconds, b.EndSeconds))
            .ToArray();

        var resolvedSfx = new List<(double StartSec, double EndSec, string Description, string Subject)>();
        var rawVisualSfx = report.Cues
            .Where(c => (c.Kind == "action-hit" || (c.Kind == "ambient-shift" && !IsSpanningAmbience(c.StartSeconds, c.EndSeconds)))
                && !OllamaSceneAudioEngineer.LooksLikeSilentCameraDirection(c.Description))
            .OrderBy(c => c.StartSeconds)
            .Take(4)
            .ToArray();

        foreach (var hit in rawVisualSfx)
        {
            var s = hit.StartSeconds;
            var e = hit.EndSeconds;

            // Snap Vision frame-level hits to overlapping or nearby acoustic bursts when present.
            var matchingAudio = (audioHints ?? [])
                .Where(a => OverlapsOrNear(s, e, a.StartSeconds, a.EndSeconds, 1.25))
                .OrderBy(a => Math.Abs(a.StartSeconds - s))
                .ThenByDescending(a => a.Strength)
                .FirstOrDefault();
            if (matchingAudio != null)
            {
                s = matchingAudio.StartSeconds;
                e = Math.Max(s + 0.35, Math.Max(e, matchingAudio.EndSeconds));
            }
            else if (s <= 0.35 && candidateBursts.Length > 0 && !candidateBursts.Any(b => b.StartSeconds <= 0.8))
            {
                // Avoid accidental 0.0s default when objective bursts occurred later in the clip.
                var bestLater = candidateBursts.OrderByDescending(b => b.Weight).First();
                s = bestLater.StartSeconds;
                e = Math.Max(s + 0.35, bestLater.EndSeconds);
            }

            resolvedSfx.Add((s, e, hit.Description, hit.Subject));
        }

        if (resolvedSfx.Count == 0 && body.ExpectedSfx is { Count: > 0 } && candidateBursts.Length > 0)
        {
            var discreteExpected = body.ExpectedSfx
                .Where(s => !string.IsNullOrWhiteSpace(s) && !s.Trim().EndsWith("ambience", StringComparison.OrdinalIgnoreCase))
                .Take(3)
                .ToArray();
            var rankedBursts = candidateBursts
                .OrderByDescending(b => b.Weight)
                .ToList();
            var usedBursts = new List<(double StartSeconds, double EndSeconds)>();
            foreach (var expectedLabel in discreteExpected)
            {
                var pick = rankedBursts.FirstOrDefault(b => !usedBursts.Any(u => OverlapsOrNear(b.StartSeconds, b.EndSeconds, u.StartSeconds, u.EndSeconds, 0.35)));
                if (pick.EndSeconds <= pick.StartSeconds) break;
                usedBursts.Add((pick.StartSeconds, pick.EndSeconds));
                resolvedSfx.Add((pick.StartSeconds, pick.EndSeconds, expectedLabel.Trim(), ""));
            }
        }

        var orderedSfx = resolvedSfx.OrderBy(h => h.StartSec).Take(4).ToArray();
        for (var i = 0; i < orderedSfx.Length; i++)
        {
            var hit = orderedSfx[i];
            var timing = ClampRange(hit.StartSec, hit.EndSec);
            var entityIds = MatchEntities($"{hit.Subject} {hit.Description}", preferCharacter: false);
            var ev = new SceneTimedEvent(
                Id: $"cue-auto-sfx-{scopeKey}-{i + 1}",
                Kind: "sound",
                Description: hit.Description.Length > 400 ? hit.Description[..400] : hit.Description,
                Timing: timing,
                EntityIds: entityIds,
                Status: status,
                TakeId: takeId);
            workspace = await store.SaveTimedEventAsync(workspaceId, shotId, ScenePromptReducer.Revision(workspace), ev, ct);
            savedSfx++;
        }

        return new AnalyzeShotCuesResponse(
            SceneMemoryApiProjection.Timeline(workspace),
            savedDialogue,
            savedSfx,
            report.Summary);
    });

    /// <summary>Director-led multi-agent audio post-production across all clips in a timeline.</summary>
    [HttpPost("workspaces/{workspaceId}/director-audio")]
    [ProducesResponseType(typeof(DirectorAudioResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<DirectorAudioResponse>> DirectorAudio(
        string workspaceId,
        DirectorAudioRequest body,
        [FromServices] ISceneVideoCritic? critic = null,
        [FromServices] ISceneAudioEngineer? audio = null,
        [FromServices] IHttpClientFactory? clients = null,
        [FromServices] ISceneMusicComposerLlm? musicLlm = null,
        CancellationToken ct = default) => Run(
        () => SceneDirectorAudioCoordinator.ExecuteAsync(store, critic, audio, workspaceId, body, ct, clients, musicLlm),
        "Director audio arrangement timed out. No changes were saved.");

    /// <summary>Composes one unified film-wide or multi-clip soundtrack via the Music Composer agent and persists film music into Scene Memory.</summary>
    [HttpPost("workspaces/{workspaceId}/music/compose")]
    [ProducesResponseType(typeof(ComposeFilmMusicResponse), StatusCodes.Status200OK)]
    public Task<ActionResult<ComposeFilmMusicResponse>> ComposeFilmMusic(
        string workspaceId,
        ComposeFilmMusicRequest body,
        [FromServices] IHttpClientFactory? clients = null,
        [FromServices] ISceneMusicComposerLlm? musicLlm = null,
        CancellationToken ct = default) => Run(async () =>
    {
        var workspace = await store.GetAsync(workspaceId, ct);
        if (ScenePromptReducer.Revision(workspace) != body.ExpectedRevision)
            throw new InvalidOperationException("Scene Memory changed. Refresh before composing film music.");

        var shots = (workspace.Prompts ?? []).ToList();
        var beats = new List<SceneMusicClipBeat>();
        long cursorMs = 0;
        if (body.Clips is { Count: > 0 })
        {
            foreach (var c in body.Clips.OrderBy(x => x.ClipSlot))
            {
                var shot = !string.IsNullOrWhiteSpace(c.ShotId)
                    ? shots.FirstOrDefault(s => string.Equals(s.Id, c.ShotId, StringComparison.Ordinal))
                    : (c.ClipSlot >= 1 && c.ClipSlot <= shots.Count ? shots[c.ClipSlot - 1] : null);
                var durMs = Math.Max(1000L, (long)Math.Round(c.DurationSeconds * 1000.0));
                beats.Add(new SceneMusicClipBeat(
                    c.ClipSlot,
                    shot?.Id ?? c.ShotId ?? $"clip-{c.ClipSlot}",
                    !string.IsNullOrWhiteSpace(c.ShotName) ? c.ShotName!.Trim() : (shot?.Label ?? $"Clip {c.ClipSlot}"),
                    cursorMs,
                    durMs,
                    shot?.Prompt ?? "",
                    c.DialogueSummary,
                    c.SfxSummary));
                cursorMs += durMs;
            }
        }
        else
        {
            for (var i = 0; i < shots.Count; i++)
            {
                var s = shots[i];
                var durMs = Math.Max(1000L, (long)Math.Round((s.DurationSeconds ?? 15.0) * 1000.0));
                beats.Add(new SceneMusicClipBeat(
                    i + 1, s.Id, string.IsNullOrWhiteSpace(s.Label) ? $"Clip {i + 1}" : s.Label.Trim(),
                    cursorMs, durMs, s.Prompt));
                cursorMs += durMs;
            }
        }

        var traceId = string.IsNullOrWhiteSpace(body.TraceRunId)
            ? $"da-{Guid.NewGuid():N}"[..16]
            : body.TraceRunId.Trim();
        var traces = DirectorAudioTraceStore.Shared;
        traces.Begin(traceId, "music", beats.Count, workspace.Name, body.Direction);
        try
        {
            var model = AgctorSDK.Core.Ollama.OllamaRuntimeConfiguration.GetDefaultModel();
            var result = await SceneMusicComposer.ComposeAsync(
                store,
                workspaceId,
                workspace,
                beats,
                body.StartMs,
                body.DurationMs,
                body.Direction,
                body.UpdateSceneMemory,
                clients,
                model,
                traceId,
                ct,
                musicLlm);
            traces.Complete(traceId, "completed", result.Summary);
            return new ComposeFilmMusicResponse(
                SceneMemoryApiProjection.Timeline(result.Workspace),
                result.Profile,
                result.Cue,
                result.CoveredClipSlots,
                result.SavedToSceneMemory,
                result.CreatedInSceneMemory,
                result.UsedAi,
                result.Summary,
                traceId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            traces.Complete(traceId, "failed", ex.Message);
            throw;
        }
    }, "Film music composition timed out. No changes were saved.");

    /// <summary>Live and completed trace events/active-calls for a Director Audio run.</summary>
    [HttpGet("director-audio/traces/{traceId}")]
    [ProducesResponseType(typeof(DirectorAudioTraceSnapshot), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<DirectorAudioTraceSnapshot> GetDirectorAudioTrace(string traceId) =>
        DirectorAudioTraceStore.Shared.GetSnapshot(traceId) is { } snapshot
            ? Ok(snapshot)
            : NotFound();

    /// <summary>Read current or historical facts for an entity, including reverse possession relationships.</summary>
    [HttpPost("workspaces/{workspaceId}/query")]
    [ProducesResponseType(typeof(SceneQueryResult), StatusCodes.Status200OK)]
    public Task<ActionResult<SceneQueryResult>> Query(string workspaceId, SceneQuery body, CancellationToken ct) => Run(() => store.QueryAsync(workspaceId, body, ct));

    private async Task<ActionResult<T>> Run<T>(Func<Task<T>> action, string? timeoutMessage = null)
    {
        try { return Ok(await action()); }
        catch (KeyNotFoundException ex) { return Failure(404, "not_found", ex.Message); }
        catch (ScenePromptInterpretationException ex) { return Failure(422, "interpretation_failed", ex.Message, ex.Attempts); }
        catch (ScenePromptValidationException ex) { return Failure(422, "invalid_scene_changes", ex.Message, ex.Issues); }
        catch (ArgumentException ex) { return Failure(400, "invalid_request", ex.Message); }
        catch (InvalidOperationException ex) { return Failure(409, "conflict", ex.Message); }
        catch (HttpRequestException) { return Failure(502, "model_unavailable", "The model could not be reached. Check Ollama and the selected chat model."); }
        catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
        { return Failure(504, "interpretation_timeout", timeoutMessage ?? "Interpretation timed out. No changes were saved."); }
    }

    private ObjectResult Failure(int status, string code, string detail, object? diagnostics = null)
    {
        var problem = new ProblemDetails { Status = status, Title = code, Detail = detail, Instance = Request.Path };
        problem.Extensions["code"] = code;
        problem.Extensions["traceId"] = HttpContext.TraceIdentifier;
        if (diagnostics != null) problem.Extensions["diagnostics"] = diagnostics;
        return new ObjectResult(problem) { StatusCode = status, ContentTypes = { "application/problem+json" } };
    }
}
