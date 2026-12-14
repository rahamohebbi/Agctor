using System.Diagnostics;
using AgctorSDK.Core.Ollama;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Host.Models.SceneMemory;

namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>
/// Director-led multi-agent audio post-production coordinator for existing timeline clips.
/// Sequentially runs Visual Critic, Dialogue Supervisor, and Audio Engineer across clips
/// while maintaining voice and musical continuity and saving curated cues into Scene Memory.
/// </summary>
public static class SceneDirectorAudioCoordinator
{
    public static async Task<DirectorAudioResponse> ExecuteAsync(
        ISceneMemoryStore store,
        ISceneVideoCritic? critic,
        ISceneAudioEngineer? audio,
        string workspaceId,
        DirectorAudioRequest body,
        CancellationToken ct,
        IHttpClientFactory? clients = null,
        ISceneMusicComposerLlm? musicLlm = null)
    {
        var workspace = await store.GetAsync(workspaceId, ct);
        if (ScenePromptReducer.Revision(workspace) != body.ExpectedRevision)
            throw new InvalidOperationException("Scene Memory changed. Refresh before running Director audio.");
        if (body.Clips is not { Count: > 0 })
            throw new ArgumentException("At least one clip is required for Director audio.");

        var mode = NormalizeMode(body.Mode);
        var wantSpeech = mode is "all" or "both" or "speech";
        var wantSfx = mode is "all" or "both" or "sfx";
        var wantMusic = mode is "all" or "music";
        var model = OllamaRuntimeConfiguration.GetDefaultModel();
        var traces = DirectorAudioTraceStore.Shared;
        var traceId = string.IsNullOrWhiteSpace(body.TraceRunId)
            ? $"da-{Guid.NewGuid():N}"[..16]
            : body.TraceRunId.Trim();
        traces.Begin(traceId, mode, body.Clips.Count, workspace.Name, body.DirectorNote);

        var completedTrace = false;
        try
        {

        var availableVoices = (body.AvailableVoices ?? [])
            .Where(v => !string.IsNullOrWhiteSpace(v.Id))
            .Select(v => new SceneDirectorVoiceOption(v.Id.Trim(), v.Label, v.Model, v.Style))
            .ToArray();
        if (availableVoices.Length == 0)
        {
            availableVoices =
            [
                new("af_heart", "Heart · Warm (Local)", "kokoro", "warm female"),
                new("af_bella", "Bella · Expressive (Local)", "kokoro", "expressive female"),
                new("af_nicole", "Nicole · Soft Whisper (Local)", "kokoro", "soft gentle female"),
                new("am_adam", "Adam · Natural Male (Local)", "kokoro", "neutral male"),
                new("am_michael", "Michael · Deep Narrator (Local)", "kokoro", "deep male"),
            ];
        }

        var orderedClips = body.Clips.OrderBy(c => c.ClipSlot).ToList();
        var clipCount = orderedClips.Count;
        var assignedSpeakerVoices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lastSpeech = new Dictionary<string, (string Shot, SpeechTransition Speech)>(StringComparer.OrdinalIgnoreCase);
        string? previousMusicDescription = null;
        string? previousAmbience = null;

        var clipSummaries = new List<DirectorAudioClipSummary>(clipCount);
        var plannedCues = new List<DirectorAudioPlannedCue>();
        var notices = new List<string>();
        var usedFallbackForAny = false;

        // Unified Film-Wide Music Phase: when music is requested ("all" or "music"), ask the dedicated
        // Music Composer agent to compose ONE unified film-length soundtrack (saving/updating Scene Memory
        // so future iterations reuse it) instead of 4 disconnected per-clip music pieces.
        var unifiedMusicHandled = false;
        SceneMusicCompositionResult? unifiedMusicResult = null;
        var shouldComposeUnifiedMusic = mode == "music" || (wantMusic && body.MusicAvailable);
        if (shouldComposeUnifiedMusic)
        {
            var musicBeats = new List<SceneMusicClipBeat>(clipCount);
            long cursorMs = 0;
            foreach (var mc in orderedClips)
            {
                var mShot = workspace.Prompts?.SingleOrDefault(p => p.Id == mc.ShotId)
                    ?? throw new KeyNotFoundException($"Shot '{mc.ShotId}' was not found in this story.");
                var mLabel = string.IsNullOrWhiteSpace(mShot.Label) ? $"Clip {mc.ClipSlot}" : mShot.Label.Trim();
                var mDurMs = Math.Max(1000L, (long)Math.Round(mc.DurationSeconds * 1000.0));
                var mDlg = SceneNativeSpeech.Script(mShot, mc.ExpectedDialogue, mc.TakeId);
                if (SceneNativeSpeech.IsPlaceholderSpeechText(mDlg)) mDlg = "";
                var mSfx = mc.ExpectedSfx is { Count: > 0 }
                    ? string.Join("; ", mc.ExpectedSfx.Where(s => !string.IsNullOrWhiteSpace(s)).Take(4))
                    : null;
                musicBeats.Add(new SceneMusicClipBeat(
                    mc.ClipSlot, mc.ShotId, mLabel, cursorMs, mDurMs, mShot.Prompt,
                    string.IsNullOrWhiteSpace(mDlg) ? null : mDlg, mSfx));
                cursorMs += mDurMs;
            }

            var directorMentionsMusic = !string.IsNullOrWhiteSpace(body.DirectorNote)
                && (mode == "music"
                    || body.DirectorNote.Contains("music", StringComparison.OrdinalIgnoreCase)
                    || body.DirectorNote.Contains("soundtrack", StringComparison.OrdinalIgnoreCase)
                    || body.DirectorNote.Contains("score", StringComparison.OrdinalIgnoreCase)
                    || body.DirectorNote.Contains("instrumental", StringComparison.OrdinalIgnoreCase));

            unifiedMusicResult = await SceneMusicComposer.ComposeAsync(
                store,
                workspaceId,
                workspace,
                musicBeats,
                requestedStartMs: null,
                requestedDurationMs: null,
                direction: directorMentionsMusic ? body.DirectorNote : null,
                forceUpdateMemory: directorMentionsMusic,
                clients: clients,
                model: model,
                traceId: traceId,
                ct: ct,
                musicLlm: musicLlm);
            workspace = unifiedMusicResult.Workspace;
            previousMusicDescription = unifiedMusicResult.Profile.MusicPrompt;
            plannedCues.Add(unifiedMusicResult.Cue);
            unifiedMusicHandled = true;

            if (mode == "music")
            {
                foreach (var b in musicBeats)
                {
                    clipSummaries.Add(new DirectorAudioClipSummary(
                        b.ClipSlot,
                        b.ShotId,
                        b.ShotName,
                        CueCount: 1,
                        AgentSteps: [unifiedMusicResult.Summary],
                        Summary: $"Covered by unified soundtrack '{unifiedMusicResult.Profile.Theme}'."));
                }
                completedTrace = true;
                traces.Complete(traceId, "completed", unifiedMusicResult.Summary);
                return new DirectorAudioResponse(
                    SceneMemoryApiProjection.Timeline(workspace),
                    mode,
                    clipSummaries,
                    plannedCues,
                    unifiedMusicResult.Summary,
                    notices,
                    TraceRunId: traceId);
            }
        }

        // Phase 1: Run all Visual Critic inspections together before Audio Engineer calls so Ollama keeps
        // the vision model resident in VRAM instead of swapping models 2N times between clips.
        var visualCuesBySlot = new Dictionary<int, SceneVisualCueReport>();
        foreach (var vClip in orderedClips)
        {
            var vShot = workspace.Prompts?.SingleOrDefault(p => p.Id == vClip.ShotId)
                ?? throw new KeyNotFoundException($"Shot '{vClip.ShotId}' was not found in this story.");
            var vCanonical = SceneNativeSpeech.Script(vShot, vClip.ExpectedDialogue, vClip.TakeId);
            if (SceneNativeSpeech.IsPlaceholderSpeechText(vCanonical))
                vCanonical = "";
            var vHasMeasured = vClip.MeasuredSpeechStartSeconds is { } vWs && vClip.MeasuredSpeechEndSeconds is { } vWe && vWe > vWs;
            if (mode == "speech" && string.IsNullOrWhiteSpace(vCanonical) && !vHasMeasured)
                continue;
            var vTranscript = (vClip.MeasuredSpeechTranscript ?? "").Trim();
            var vMatches = vHasMeasured && !string.IsNullOrWhiteSpace(vCanonical)
                && !string.IsNullOrWhiteSpace(vTranscript)
                && SceneNativeSpeech.Matches(vCanonical, vTranscript);

            var hasOverviewFrames = vClip.CueFrames is { Frames.Count: >= 2 };
            var hasSpeechFrames = vClip.CueFrames is { SpeechFrames.Count: >= 2 };
            var needVisualCritic = critic != null
                && (hasSpeechFrames || (hasOverviewFrames && !(mode == "speech" && vMatches)));
            if (needVisualCritic)
            {
                var vAudioHints = vClip.CueFrames?.AudioEvents?
                    .Where(h => double.IsFinite(h.StartSeconds) && double.IsFinite(h.EndSeconds) && h.EndSeconds > h.StartSeconds && h.StartSeconds >= 0)
                    .Select(h => new SceneCueTimeHint(h.StartSeconds, h.EndSeconds, double.IsFinite(h.Strength) ? Math.Clamp(h.Strength, 0.1, 1.0) : 0.8))
                    .Where(h => OutsideSpeech(vClip, h))
                    .OrderBy(h => h.StartSeconds)
                    .ToArray();
                var vMotionHints = vClip.CueFrames?.VisualMotionWindows?
                    .Where(h => double.IsFinite(h.StartSeconds) && double.IsFinite(h.EndSeconds) && h.EndSeconds > h.StartSeconds && h.StartSeconds >= 0)
                    .Select(h => new SceneCueTimeHint(h.StartSeconds, h.EndSeconds, double.IsFinite(h.Strength) ? Math.Clamp(h.Strength, 0.1, 1.0) : 0.7))
                    .OrderBy(h => h.StartSeconds)
                    .ToArray();
                var cueFrames = new SceneCueFrames(
                    vClip.CueFrames!.Frames,
                    vClip.CueFrames.Seconds,
                    vClip.CueFrames.DurationSeconds,
                    vAudioHints,
                    vMotionHints,
                    vClip.CueFrames.SpeechFrames,
                    vClip.CueFrames.SpeechSeconds,
                    vClip.MeasuredSpeechStartSeconds,
                    vClip.MeasuredSpeechEndSeconds,
                    vClip.CueFrames.SpeechTailEndSeconds);
                // Keep the visual pass independent. Feeding previous guesses to the
                // critic lets a stale automatic cue become its own confirmation.
                var vcEx = traces.StartCall(traceId, "Director", "Visual critic", "agent", "agent", "visual-cues", $"Inspect Clip {vClip.ClipSlot}", $"Visual critic inspecting {cueFrames.Frames.Count} frame(s) and {(vAudioHints?.Length ?? 0)} acoustic burst(s) for Clip {vClip.ClipSlot}.");
                var vcSw = Stopwatch.StartNew();
                var vReport = await critic!.InspectCuesAsync(
                    vShot.Prompt,
                    cueFrames,
                    string.IsNullOrWhiteSpace(vCanonical) ? null : vCanonical,
                    ct);
                vcSw.Stop();
                visualCuesBySlot[vClip.ClipSlot] = vReport;
                traces.CompleteCall(
                    traceId, vcEx, "Visual critic", "Director", "agent", "agent", "visual-cues", $"Inspect Clip {vClip.ClipSlot}", "completed",
                    DirectorAudioTraceStore.ElapsedMs(vcSw),
                    $"Clip {vClip.ClipSlot}: Visual critic observed {vReport.Cues.Count} cue(s) — {vReport.Summary}");
            }
            else if (mode == "speech" && vMatches)
            {
                var vcSkipEx = traces.StartCall(traceId, "Director", "Visual critic", "agent", "agent", "visual-cues", $"Inspect Clip {vClip.ClipSlot}", $"Checking whether visual timing is needed for Clip {vClip.ClipSlot}.");
                traces.CompleteCall(traceId, vcSkipEx, "Director", "Visual critic", "agent", "agent", "visual-cues", $"Inspect Clip {vClip.ClipSlot}", "skipped", 1, $"Skipped Visual Critic on Clip {vClip.ClipSlot}: Whisper transcript already matches canonical Scene Memory dialogue.");
            }
        }

        // Phase 2: Sequential Dialogue Supervisor -> Audio Engineer across clips (text model stays loaded in VRAM).
        foreach (var clip in orderedClips)
        {
            var shot = workspace.Prompts?.SingleOrDefault(p => p.Id == clip.ShotId)
                ?? throw new KeyNotFoundException($"Shot '{clip.ShotId}' was not found in this story.");
            var shotLabel = string.IsNullOrWhiteSpace(shot.Label) ? $"Clip {clip.ClipSlot}" : shot.Label.Trim();
            var agentSteps = new List<string>();

            var knownIds = (shot.DesignSnapshots?.Select(e => e.Id)
                ?? shot.KnownEntityIds
                ?? workspace.Entities
                    .Where(e => e.CreatedAtSequence == null || e.CreatedAtSequence <= shot.LastSequence)
                    .Select(e => e.Id))
                .ToHashSet(StringComparer.Ordinal);
            var entities = workspace.Entities
                .Where(e => knownIds.Contains(e.Id))
                .Select(e =>
                {
                    string? voiceDesc = null;
                    e.Studio?.Defaults?.TryGetValue("voice", out voiceDesc);
                    return new SceneDirectorEntityInfo(e.Id, e.Name, e.Kind, voiceDesc);
                })
                .ToArray();

            var performance = ScenePerformance.At(workspace, shot);
            var transitions = new Dictionary<string, SpeechTransition>(StringComparer.OrdinalIgnoreCase);
            // Restore earlier performances when retrying a single clip. Never read from later shots.
            if (clip == orderedClips[0])
            {
                foreach (var prior in (workspace.Prompts ?? []).TakeWhile(p => p.Id != shot.Id))
                foreach (var item in prior.TimedEvents ?? [])
                foreach (var saved in item.SpeechTransitions ?? [])
                {
                    lastSpeech[saved.Speaker] = (prior.Id, saved);
                    if (availableVoices.Any(v => v.Id == saved.Voice)) assignedSpeakerVoices[saved.Speaker] = saved.Voice;
                }
            }
            foreach (var actor in performance.Characters)
            {
                var explicitVoice = availableVoices.FirstOrDefault(v => v.Id.Equals(actor.Voice, StringComparison.OrdinalIgnoreCase));
                if (explicitVoice != null) assignedSpeakerVoices[actor.Name] = explicitVoice.Id;
            }
            // Seed assigned speaker voices from shot character entities if not yet locked.
            foreach (var ent in entities.Where(e => string.Equals(e.Kind, "Character", StringComparison.OrdinalIgnoreCase)))
            {
                if (!assignedSpeakerVoices.ContainsKey(ent.Name) && !string.IsNullOrWhiteSpace(ent.VoiceDescription))
                {
                    var matchedVoice = SelectVoiceFromDescription(ent.VoiceDescription, availableVoices);
                    if (matchedVoice != null) assignedSpeakerVoices[ent.Name] = matchedVoice;
                }
            }

            var audioHints = clip.CueFrames?.AudioEvents?
                .Where(h => double.IsFinite(h.StartSeconds) && double.IsFinite(h.EndSeconds) && h.EndSeconds > h.StartSeconds && h.StartSeconds >= 0)
                .Select(h => new SceneCueTimeHint(h.StartSeconds, h.EndSeconds, double.IsFinite(h.Strength) ? Math.Clamp(h.Strength, 0.1, 1.0) : 0.8))
                .Where(h => OutsideSpeech(clip, h))
                .OrderBy(h => h.StartSeconds)
                .ToArray();
            var motionHints = clip.CueFrames?.VisualMotionWindows?
                .Where(h => double.IsFinite(h.StartSeconds) && double.IsFinite(h.EndSeconds) && h.EndSeconds > h.StartSeconds && h.StartSeconds >= 0)
                .Select(h => new SceneCueTimeHint(h.StartSeconds, h.EndSeconds, double.IsFinite(h.Strength) ? Math.Clamp(h.Strength, 0.1, 1.0) : 0.7))
                .OrderBy(h => h.StartSeconds)
                .ToArray();

            var canonicalDialogue = SceneNativeSpeech.Script(shot, clip.ExpectedDialogue, clip.TakeId);
            if (SceneNativeSpeech.IsPlaceholderSpeechText(canonicalDialogue))
                canonicalDialogue = "";
            var hasMeasuredWindow = clip.MeasuredSpeechStartSeconds is { } ws0 && clip.MeasuredSpeechEndSeconds is { } we0 && we0 > ws0;
            var measuredTranscript = (clip.MeasuredSpeechTranscript ?? "").Trim();
            var whisperMatchesCanonical = hasMeasuredWindow && !string.IsNullOrWhiteSpace(canonicalDialogue)
                && !string.IsNullOrWhiteSpace(measuredTranscript)
                && SceneNativeSpeech.Matches(canonicalDialogue, measuredTranscript);

            // Fast-path skip for silent clips in speech-only mode (no LLM calls wasted).
            if (mode == "speech" && string.IsNullOrWhiteSpace(canonicalDialogue) && !hasMeasuredWindow)
            {
                var skipEx = traces.StartCall(traceId, "Director", "Dialogue supervisor", "agent", "agent", "speech", $"Clip {clip.ClipSlot}", $"Clip {clip.ClipSlot} ({shotLabel}) has no dialogue or measured speech.");
                traces.CompleteCall(traceId, skipEx, "Director", "Dialogue supervisor", "agent", "agent", "speech", $"Clip {clip.ClipSlot}", "skipped", 1, $"Skipped silent Clip {clip.ClipSlot} ({shotLabel}) in speech mode.");
                clipSummaries.Add(new DirectorAudioClipSummary(clip.ClipSlot, clip.ShotId, shotLabel, 0, ["Skipped silent clip in speech mode."], "No dialogue in this clip."));
                continue;
            }

            // 1. Reuse Phase 1 Visual Critic cues for exact speech end & SFX timing.
            visualCuesBySlot.TryGetValue(clip.ClipSlot, out var visualCues);
            if (visualCues != null)
                agentSteps.Add($"Visual Critic observed {visualCues.Cues.Count} timestamped cue(s).");

            // 2. Dialogue Supervisor reconciles Whisper transcript + acoustic tail + Visual Critic lip-sync end
            SceneSpeechReport? measuredSpeech = null;
            var maxClipSec = Math.Max(0.5, clip.DurationSeconds);
            if (clip.MeasuredSpeechStartSeconds is { } ws && clip.MeasuredSpeechEndSeconds is { } we && we > ws)
            {
                var effectiveEnd = Math.Min(maxClipSec, we);
                var extendedBy = "";
                if (clip.CueFrames?.SpeechTailEndSeconds is { } tailEnd && tailEnd > effectiveEnd + 0.12 && tailEnd <= Math.Min(maxClipSec, ws + 8.0))
                {
                    effectiveEnd = Math.Min(maxClipSec, tailEnd);
                    extendedBy = "acoustic tail";
                }
                var matchingLip = visualCues?.Cues
                    .Where(c => string.Equals(c.Kind, "lip-sync", StringComparison.OrdinalIgnoreCase)
                        && c.StartSeconds <= effectiveEnd + 0.75
                        && c.EndSeconds > effectiveEnd + 0.12
                        && c.EndSeconds <= Math.Min(maxClipSec, ws + 8.0))
                    .OrderByDescending(c => c.EndSeconds)
                    .FirstOrDefault();
                if (matchingLip != null)
                {
                    effectiveEnd = Math.Min(maxClipSec, Math.Max(effectiveEnd, matchingLip.EndSeconds));
                    extendedBy = string.IsNullOrEmpty(extendedBy) ? "video frames" : $"{extendedBy} + video frames";
                }

                var tr = measuredTranscript;
                var matches = whisperMatchesCanonical;
                IReadOnlyList<SceneSpeechIssue>? issues = null;
                var status = matches ? "matched" : "uncertain";
                if (!matches && !string.IsNullOrWhiteSpace(canonicalDialogue))
                    issues = [new(0, tr.Length, "Measured transcript differs from Scene Memory canonical dialogue.")];
                measuredSpeech = new SceneSpeechReport(
                    status,
                    "en",
                    matches ? 0.95 : 0.65,
                    tr,
                    !string.IsNullOrEmpty(extendedBy)
                        ? $"Dialogue Supervisor extended speech end from {we:F2}s to {effectiveEnd:F2}s via {extendedBy}."
                        : (matches ? "Dialogue Supervisor verified spoken timing." : "Dialogue Supervisor aligned Scene Memory line to measured window."),
                    issues,
                    [new(string.IsNullOrWhiteSpace(tr) ? canonicalDialogue : tr, ws, effectiveEnd)],
                    "ready");
                var dsMsg = !string.IsNullOrEmpty(extendedBy)
                    ? $"Clip {clip.ClipSlot}: Extended speech end {we:F2}s -> {effectiveEnd:F2}s via {extendedBy} (length {(effectiveEnd - ws):F2}s)."
                    : matches
                        ? $"Clip {clip.ClipSlot}: Verified Whisper window {ws:F2}s-{effectiveEnd:F2}s matches Scene Memory dialogue."
                        : $"Clip {clip.ClipSlot}: Anchored canonical line to measured window {ws:F2}s-{effectiveEnd:F2}s (status: {status}).";
                var dsEx = traces.StartCall(traceId, "Director", "Dialogue supervisor", "agent", "agent", "dialogue", $"Sync Clip {clip.ClipSlot}", dsMsg);
                traces.CompleteCall(traceId, dsEx, "Dialogue supervisor", "Director", "agent", "agent", "dialogue", $"Sync Clip {clip.ClipSlot}", "completed", 1, dsMsg);
                agentSteps.Add(dsMsg);
            }
            else if (!string.IsNullOrWhiteSpace(canonicalDialogue))
            {
                var lip = visualCues?.Cues.FirstOrDefault(c => string.Equals(c.Kind, "lip-sync", StringComparison.OrdinalIgnoreCase) && c.EndSeconds > c.StartSeconds);
                if (lip != null)
                {
                    var ls = Math.Clamp(lip.StartSeconds, 0, Math.Max(0, maxClipSec - 0.3));
                    var le = Math.Clamp(lip.EndSeconds, ls + 0.3, maxClipSec);
                    measuredSpeech = new SceneSpeechReport(
                        "matched",
                        "en",
                        lip.Confidence,
                        canonicalDialogue,
                        $"Dialogue Supervisor anchored canonical line to examined lip-sync frames ({ls:F2}s-{le:F2}s).",
                        null,
                        [new(canonicalDialogue, ls, le)],
                        "ready");
                }
                var dsMsg = measuredSpeech?.Words is { Count: > 0 } mw
                    ? $"Clip {clip.ClipSlot}: Anchored canonical dialogue to examined video frames {mw[0].StartSeconds:F2}s-{mw[0].EndSeconds:F2}s."
                    : $"Clip {clip.ClipSlot}: Supplied canonical Scene Memory dialogue (no measured Whisper window).";
                var dsEx = traces.StartCall(traceId, "Director", "Dialogue supervisor", "agent", "agent", "dialogue", $"Sync Clip {clip.ClipSlot}", dsMsg);
                traces.CompleteCall(traceId, dsEx, "Dialogue supervisor", "Director", "agent", "agent", "dialogue", $"Sync Clip {clip.ClipSlot}", "completed", 1, dsMsg);
                agentSteps.Add(dsMsg);
            }

            // 3. Audio Engineer curates tracks & timings under Director continuity
            var durationSec = Math.Max(1, (int)Math.Round(clip.DurationSeconds));
            SceneClipTimelinePlan? arranged = null;
            if (audio != null)
            {
                var perClipMode = unifiedMusicHandled && mode == "all" ? "both" : mode;
                var ctx = new SceneDirectorClipContext(
                    StoryPrompt: workspace.Name,
                    ClipPrompt: shot.Prompt,
                    ClipSlot: clip.ClipSlot,
                    ClipCount: clipCount,
                    DurationSeconds: durationSec,
                    Mode: perClipMode,
                    DirectorNote: body.DirectorNote,
                    VisualCues: visualCues,
                    MeasuredSpeech: measuredSpeech,
                    AudioEvents: audioHints,
                    VisualMotionWindows: motionHints,
                    Entities: entities,
                    AvailableVoices: availableVoices,
                    AssignedSpeakerVoices: new Dictionary<string, string>(assignedSpeakerVoices, StringComparer.OrdinalIgnoreCase),
                    ExpectedSpeechText: string.IsNullOrWhiteSpace(canonicalDialogue) ? null : canonicalDialogue,
                    PreviousMusicDescription: previousMusicDescription,
                    ContinuousMusic: wantMusic && !unifiedMusicHandled,
                    MusicAvailable: body.MusicAvailable && !unifiedMusicHandled,
                    ExpectedSfx: clip.ExpectedSfx,
                    Performance: performance,
                    PreviousSpeech: lastSpeech.Values.Select(v => v.Speech).ToArray(),
                    PreviousAmbience: previousAmbience);
                var aeEx = traces.StartCall(traceId, "Director", "Audio Engineer", "agent", "agent", "arrange", $"Arrange Clip {clip.ClipSlot}", $"Audio Engineer curating {mode} tracks for Clip {clip.ClipSlot} ({shotLabel}).");
                var llmEx = traces.StartCall(traceId, "Audio Engineer", "Ollama", "agent", "llm", "arrange", $"Model {model}", $"Calling Ollama ({model}) for Clip {clip.ClipSlot} audio plan.", toDetail: model);
                var aeSw = Stopwatch.StartNew();
                arranged = await audio.ArrangeDirectorClipAsync(ctx, model, ct);
                aeSw.Stop();
                var aeElapsed = DirectorAudioTraceStore.ElapsedMs(aeSw);
                traces.CompleteCall(
                    traceId, llmEx, "Ollama", "Audio Engineer", "llm", "agent", "arrange", $"Model {model}",
                    arranged != null ? "completed" : "fallback",
                    aeElapsed,
                    arranged != null
                        ? $"Ollama returned {arranged.Cues.Count} cue(s) for Clip {clip.ClipSlot}."
                        : $"Ollama unavailable or timed out for Clip {clip.ClipSlot}; switching to deterministic anchors.",
                    fromDetail: model);
                traces.CompleteCall(
                    traceId, aeEx, "Audio Engineer", "Director", "agent", "agent", "arrange", $"Arrange Clip {clip.ClipSlot}",
                    arranged != null ? "completed" : "fallback",
                    aeElapsed,
                    arranged != null
                        ? $"Clip {clip.ClipSlot}: Audio Engineer curated {arranged.Cues.Count} cue(s) — {arranged.Summary}"
                        : $"Clip {clip.ClipSlot}: Audio Engineer fell back to deterministic anchors.");
            }

            if (arranged == null)
            {
                usedFallbackForAny = true;
                arranged = BuildDeterministicFallback(clip, shot.Prompt, durationSec, mode, body.DirectorNote, canonicalDialogue, visualCues, audioHints, motionHints, entities, availableVoices, assignedSpeakerVoices);
                agentSteps.Add("Director synthesized deterministic fallback cues (Audio Engineer LLM offline).");
            }
            else
            {
                agentSteps.Add($"Audio Engineer arranged {arranged.Cues.Count} cue(s): {arranged.Summary}");
            }

            // Refine discrete SFX cues against measured audio bursts + enforce studio volume hierarchy + guarantee SFX safety net
            var takeId = string.IsNullOrWhiteSpace(clip.TakeId) ? null : clip.TakeId.Trim();
            var statusTag = takeId != null ? "confirmed" : "planned";
            var scopeKey = takeId ?? "plan";
            var maxMs = Math.Max(1000L, (long)Math.Round(clip.DurationSeconds * 1000));
            var whisperDelivery = $"{body.DirectorNote} {shot.Prompt}".Contains("whisper", StringComparison.OrdinalIgnoreCase);

            var measuredUsable = measuredSpeech != null
                && !string.Equals(measuredSpeech.Status, "uncertain", StringComparison.OrdinalIgnoreCase)
                && measuredSpeech.Issues is not { Count: > 0 }
                && !SceneNativeSpeech.IsPlaceholderSpeechText(measuredSpeech.Transcript);
            var clipAllowsSpeech = wantSpeech && (!string.IsNullOrWhiteSpace(canonicalDialogue) || measuredUsable || SceneNativeSpeech.HasExplicitSpokenLines(body.DirectorNote));

            var evidence = new SceneSoundEvidence(shot, body.DirectorNote, visualCues, takeId);
            var finalClipCues = new List<SceneTimelineCue>();
            foreach (var c in arranged.Cues)
            {
                var trackKind = string.Equals(c.TrackKind, "speech", StringComparison.OrdinalIgnoreCase) ? "speech" : "audio";
                if (trackKind == "speech")
                {
                    if (!clipAllowsSpeech) continue;
                    var rawSpeechText = string.IsNullOrWhiteSpace(c.Prompt) ? c.Label : c.Prompt;
                    if (SceneNativeSpeech.IsPlaceholderSpeechText(rawSpeechText)) continue;
                    if (finalClipCues.Any(existing =>
                        existing.TrackKind == "speech"
                        && Math.Abs(existing.StartMs - c.StartMs) <= 500
                        && string.Equals((existing.Prompt ?? existing.Label).Trim(), rawSpeechText.Trim(), StringComparison.OrdinalIgnoreCase)))
                        continue;
                }
                if (trackKind == "audio")
                {
                    var isMusic = string.Equals(c.Kind, "music", StringComparison.OrdinalIgnoreCase) || string.Equals(c.Kind, "original-bed", StringComparison.OrdinalIgnoreCase);
                    if (isMusic && (!wantMusic || unifiedMusicHandled)) continue;
                    if (!isMusic && (!wantSfx || c.Kind is not ("ambience" or "sfx"))) continue;
                    if (!isMusic && OllamaSceneAudioEngineer.LooksLikeSilentCameraDirection($"{c.Prompt} {c.Label}"))
                        continue;
                }

                var updated = c;
                if (trackKind == "speech")
                {
                    var spName = performance.SpeakerFor(workspace, shot.Id, c.Prompt ?? c.Label, c.Speaker);
                    if (string.IsNullOrWhiteSpace(spName))
                        spName = performance.Characters.Count == 1 ? performance.Characters[0].Name : "Speaker 1";
                    var chosenVoice = !string.IsNullOrWhiteSpace(c.Voice) ? c.Voice!.Trim() : availableVoices[0].Id;
                    if (assignedSpeakerVoices.TryGetValue(spName, out var lockedVoice))
                        chosenVoice = lockedVoice;
                    else
                        assignedSpeakerVoices[spName] = chosenVoice;

                    lastSpeech.TryGetValue(spName, out var priorLine);
                    var transition = performance.Transition(spName, chosenVoice, priorLine.Shot, priorLine.Speech);
                    transitions[spName] = transition;
                    var speechStartMs = c.StartMs;
                    var speechDurationMs = c.DurationMs;
                    if (measuredSpeech?.Words is { Count: > 0 } mWords)
                    {
                        var measuredStartMs = Math.Clamp((long)Math.Round(mWords[0].StartSeconds * 1000.0), 0, maxMs - 250);
                        var measuredEndMs = Math.Clamp((long)Math.Round(mWords[^1].EndSeconds * 1000.0), measuredStartMs + 250, maxMs);
                        if (Math.Abs(speechStartMs - measuredStartMs) <= 1250 && speechStartMs + speechDurationMs < measuredEndMs)
                            speechDurationMs = Math.Clamp(measuredEndMs - speechStartMs, 250, maxMs - speechStartMs);
                    }

                    var baseSpeechGain = c.GainDb == 0
                        ? (whisperDelivery || string.Equals(chosenVoice, "af_nicole", StringComparison.OrdinalIgnoreCase) ? 3.5 : 3.0)
                        : Math.Clamp(c.GainDb, -18.0, 6.0);
                    updated = c with
                    {
                        ClipSlot = clip.ClipSlot,
                        DurationMs = speechDurationMs,
                        Speaker = spName,
                        Voice = chosenVoice,
                        Model = availableVoices.FirstOrDefault(v => string.Equals(v.Id, chosenVoice, StringComparison.OrdinalIgnoreCase))?.Model ?? "kokoro",
                        GainDb = ApplyDirectorVolumeHints(baseSpeechGain, "speech", body.DirectorNote),
                    };
                }
                else if (string.Equals(c.Kind, "music", StringComparison.OrdinalIgnoreCase) || string.Equals(c.Kind, "original-bed", StringComparison.OrdinalIgnoreCase))
                {
                    var musicDesc = !string.IsNullOrWhiteSpace(c.Prompt) ? c.Prompt : c.Label;
                    if (!string.IsNullOrWhiteSpace(musicDesc)) previousMusicDescription = musicDesc.Trim();
                    var baseMusicGain = c.GainDb == 0 ? -5.5 : Math.Clamp(c.GainDb, -18.0, 0.0);
                    updated = c with
                    {
                        ClipSlot = clip.ClipSlot,
                        TrackIndex = 1,
                        Model = body.MusicAvailable ? "acestep" : "preserve",
                        GainDb = ApplyDirectorVolumeHints(baseMusicGain, "music", body.DirectorNote),
                    };
                }
                else
                {
                    // Snap discrete SFX start to nearby measured acoustic burst only for small timing corrections
                    var startSec = c.StartMs / 1000.0;
                    var isAmbience = string.Equals(c.Kind, "ambience", StringComparison.OrdinalIgnoreCase);
                    if (!isAmbience && c.SyncAnchor == null && audioHints is { Length: > 0 })
                    {
                        var near = audioHints.Where(a => Math.Abs(a.StartSeconds - startSec) <= 0.35 && a.Strength >= 0.5)
                            .MinBy(a => Math.Abs(a.StartSeconds - startSec));
                        if (near != null)
                        {
                            var snappedStart = Math.Clamp((long)Math.Round(near.StartSeconds * 1000.0), 0, maxMs - 250);
                            updated = c with
                            {
                                StartMs = snappedStart,
                                DurationMs = Math.Clamp(c.DurationMs, 250, maxMs - snappedStart),
                                SyncAnchor = new("audio-burst", snappedStart, near.Strength, c.Label, "Audio Engineer"),
                            };
                        }
                    }
                    var baseGain = updated.GainDb == 0
                        ? (isAmbience ? -11.0 : -3.5)
                        : (isAmbience ? Math.Clamp(updated.GainDb, -18.0, -3.0) : Math.Clamp(updated.GainDb, -18.0, 4.0));
                    updated = updated with
                    {
                        ClipSlot = clip.ClipSlot,
                        TrackIndex = isAmbience ? 3 : 2,
                        Model = "local-sfx",
                        GainDb = ApplyDirectorVolumeHints(baseGain, isAmbience ? "ambience" : "sfx", body.DirectorNote),
                    };
                }

                if (updated.TrackKind == "audio" && updated.Kind is "sfx" or "ambience")
                {
                    updated = updated with { Speaker = null, Voice = null };
                    var duplicate = finalClipCues.FindIndex(other => SameEffect(other, updated));
                    if (duplicate >= 0)
                    {
                        // Prefer the descriptive Foley cue over a short label from the same hit.
                        var prior = finalClipCues[duplicate];
                        var preferred = (updated.Prompt?.Length ?? 0) > (prior.Prompt?.Length ?? 0) ? updated : prior;
                        var start = Math.Min(prior.StartMs, updated.StartMs);
                        var end = Math.Max(prior.StartMs + prior.DurationMs, updated.StartMs + updated.DurationMs);
                        finalClipCues[duplicate] = updated.Kind == "ambience"
                            ? preferred with { StartMs = start, DurationMs = end - start }
                            : preferred with { DurationMs = Math.Min(prior.DurationMs, updated.DurationMs) };
                        continue;
                    }
                }
                finalClipCues.Add(updated);
            }

            // Recovered candidates go through the same evidence review as model proposals.
            if (wantSfx && !finalClipCues.Any(c => c.TrackKind == "audio" && c.Kind is "sfx" or "ambience"))
            {
                var recoveredSfx = BuildDeterministicSfxCues(
                    clip, shot.Prompt, maxMs, body.DirectorNote, visualCues, audioHints, motionHints);
                if (recoveredSfx.Count > 0)
                {
                    finalClipCues.AddRange(recoveredSfx);
                    agentSteps.Add($"Director grounded {recoveredSfx.Count} SFX/ambience cue(s) from video/audio anchors.");
                }
            }

            foreach (var (name, transition) in transitions) lastSpeech[name] = (shot.Id, transition);
            var accepted = new List<SceneTimelineCue>();
            foreach (var candidate in finalClipCues)
            {
                var reviewed = evidence.Review(candidate, maxMs);
                if (reviewed == null) continue;
                if (reviewed.Kind is "sfx" or "ambience")
                {
                    if (accepted.Any(other => SameEffect(other, reviewed))) continue;
                    if (reviewed.Kind == "ambience" && accepted.Any(other => other.Kind == "ambience")) continue;
                }
                accepted.Add(reviewed);
            }
            if (accepted.Count < finalClipCues.Count)
                agentSteps.Add($"Omitted {finalClipCues.Count - accepted.Count} unsupported or duplicate sound cue(s).");
            finalClipCues = accepted;
            previousAmbience = accepted.FirstOrDefault(c => c.Kind == "ambience")?.Prompt;

            // Persist curated cues cleanly into Scene Memory
            var savedDialogueCount = 0;
            var savedSoundCount = 0;
            var smEx = traces.StartCall(traceId, "Director", "Scene Memory", "agent", "memory", "persist", $"Save Clip {clip.ClipSlot}", $"Saving curated cues for Clip {clip.ClipSlot} into Scene Memory ({statusTag}).");
            var smSw = Stopwatch.StartNew();
            if (wantSpeech)
            {
                var dlgCue = clipAllowsSpeech
                    ? finalClipCues.FirstOrDefault(c => c.TrackKind == "speech" && !SceneNativeSpeech.IsPlaceholderSpeechText(c.Prompt))
                    : null;
                if (dlgCue != null && !(shot.TimedEvents ?? []).Any(e => e.Protected && e.Id == $"cue-auto-dlg-{scopeKey}"))
                {
                    var savedWords = string.IsNullOrWhiteSpace(canonicalDialogue) ? dlgCue.Prompt! : canonicalDialogue;
                    var dlgEnd = Math.Clamp(dlgCue.StartMs + Math.Max(250, dlgCue.DurationMs), dlgCue.StartMs + 250, maxMs);
                    var charIds = entities
                        .Where(e => string.Equals(e.Kind, "Character", StringComparison.OrdinalIgnoreCase)
                            && (dlgCue.Speaker?.Contains(e.Name, StringComparison.OrdinalIgnoreCase) == true || entities.Length == 1))
                        .Select(e => e.Id)
                        .Take(2)
                        .ToArray();
                    var dlgEv = new SceneTimedEvent(
                        Id: $"cue-auto-dlg-{scopeKey}",
                        Kind: "dialogue",
                        Description: $"{dlgCue.Speaker ?? "Speaker"} speaks",
                        Timing: new SceneTimeRange(dlgCue.StartMs, dlgEnd),
                        EntityIds: charIds,
                        Status: statusTag,
                        TakeId: takeId,
                        Dialogue: savedWords.Length > 4000 ? savedWords[..4000] : savedWords,
                        SpeechTransitions: transitions.Values.ToArray());
                    workspace = await store.SaveTimedEventAsync(workspaceId, clip.ShotId, ScenePromptReducer.Revision(workspace), dlgEv, ct);
                    savedDialogueCount++;
                }
                else
                {
                    // Clean up any stale placeholder dialogue event (e.g. "None") previously saved on a silent shot.
                    var currentShot = workspace.Prompts?.SingleOrDefault(p => p.Id == clip.ShotId);
                    var bogusDlgIds = (currentShot?.TimedEvents ?? [])
                        .Where(e => string.Equals(e.Kind, "dialogue", StringComparison.OrdinalIgnoreCase)
                            && !e.Protected && SceneNativeSpeech.IsPlaceholderSpeechText(e.Dialogue))
                        .Select(e => e.Id)
                        .ToArray();
                    foreach (var oldId in bogusDlgIds)
                        workspace = await store.DeleteTimedEventAsync(workspaceId, clip.ShotId, oldId, ScenePromptReducer.Revision(workspace), ct);
                }
            }

            if (wantSfx)
            {
                var currentShot = workspace.Prompts?.SingleOrDefault(p => p.Id == clip.ShotId);
                var staleIds = (currentShot?.TimedEvents ?? [])
                    .Where(e => string.Equals(e.Kind, "sound", StringComparison.OrdinalIgnoreCase)
                        && !e.Protected && e.Id.StartsWith($"cue-auto-sfx-{scopeKey}-", StringComparison.Ordinal))
                    .Select(e => e.Id)
                    .ToArray();
                foreach (var oldId in staleIds)
                    workspace = await store.DeleteTimedEventAsync(workspaceId, clip.ShotId, oldId, ScenePromptReducer.Revision(workspace), ct);

                var soundCues = finalClipCues
                    .Where(c => c.TrackKind == "audio" && c.Kind is "sfx" or "ambience")
                    .OrderBy(c => c.StartMs)
                    .Take(4)
                    .ToArray();
                for (var idx = 0; idx < soundCues.Length; idx++)
                {
                    if ((currentShot?.TimedEvents ?? []).Any(e => e.Protected && e.Id == $"cue-auto-sfx-{scopeKey}-{idx + 1}"))
                        continue;
                    var sc = soundCues[idx];
                    var sEnd = Math.Clamp(sc.StartMs + Math.Max(250, sc.DurationMs), sc.StartMs + 250, maxMs);
                    var desc = (!string.IsNullOrWhiteSpace(sc.Prompt) ? sc.Prompt : sc.Label).Trim();
                    if (string.Equals(sc.Kind, "ambience", StringComparison.OrdinalIgnoreCase) && !desc.Contains("ambience", StringComparison.OrdinalIgnoreCase))
                        desc += " ambience";
                    var sfxEv = new SceneTimedEvent(
                        Id: $"cue-auto-sfx-{scopeKey}-{idx + 1}",
                        Kind: "sound",
                        Description: desc.Length > 400 ? desc[..400] : desc,
                        Timing: new SceneTimeRange(sc.StartMs, sEnd),
                        EntityIds: [],
                        Status: statusTag,
                        TakeId: takeId);
                    workspace = await store.SaveTimedEventAsync(workspaceId, clip.ShotId, ScenePromptReducer.Revision(workspace), sfxEv, ct);
                    savedSoundCount++;
                }
            }
            smSw.Stop();
            traces.CompleteCall(
                traceId, smEx, "Scene Memory", "Director", "memory", "agent", "persist", $"Save Clip {clip.ClipSlot}",
                "completed", DirectorAudioTraceStore.ElapsedMs(smSw),
                $"Clip {clip.ClipSlot}: Saved {savedDialogueCount} dialogue + {savedSoundCount} sound event(s) ({statusTag}) to Scene Memory.");

            foreach (var c in finalClipCues)
            {
                var prompt = !string.IsNullOrWhiteSpace(c.Prompt) ? c.Prompt : c.Label;
                plannedCues.Add(new DirectorAudioPlannedCue(
                    ClipSlot: clip.ClipSlot,
                    TrackKind: c.TrackKind,
                    TrackIndex: c.TrackIndex,
                    ClipLocalStartMs: c.StartMs,
                    DurationMs: c.DurationMs,
                    Kind: c.Kind,
                    Label: c.Label,
                    Prompt: prompt,
                    Speaker: c.Speaker,
                    Voice: c.Voice,
                    Model: c.Model ?? (c.TrackKind == "speech" ? "kokoro" : "local-sfx"),
                    GainDb: c.GainDb,
                    SyncMode: c.SyncAnchor?.Mode ?? "scene-memory",
                    SyncDescription: c.SyncAnchor?.Description ?? $"Director · {shotLabel}",
                    VerifiedBy: c.SyncAnchor?.VerifiedBy ?? "Director + Audio Engineer",
                    ShotId: clip.ShotId,
                    ShotName: shotLabel,
                    SpeechTransition: c.TrackKind == "speech" && c.Speaker != null ? transitions.GetValueOrDefault(c.Speaker) : null));
            }

            clipSummaries.Add(new DirectorAudioClipSummary(
                ClipSlot: clip.ClipSlot,
                ShotId: clip.ShotId,
                ShotName: shotLabel,
                CueCount: finalClipCues.Count,
                AgentSteps: agentSteps,
                Summary: arranged.Summary));
        }

        if (usedFallbackForAny)
            notices.Add("Audio Engineer LLM was unavailable for one or more clips; Director used measured video/audio anchors instead.");

        var summary = $"Director arranged {plannedCues.Count} cue(s) across {clipSummaries.Count} clip(s) using Visual Critic, Dialogue Supervisor, and Audio Engineer.";
        completedTrace = true;
        traces.Complete(traceId, "completed", summary);
        return new DirectorAudioResponse(
            SceneMemoryApiProjection.Timeline(workspace),
            mode,
            clipSummaries,
            plannedCues,
            summary,
            notices,
            TraceRunId: traceId);
        }
        catch (Exception ex) when (!completedTrace)
        {
            traces.Complete(traceId, "failed", ex.Message);
            throw;
        }
    }

    // A consonant is not an independent timecode for an effect.
    private static bool OutsideSpeech(DirectorAudioClipInput clip, SceneCueTimeHint hint)
    {
        if (clip.MeasuredSpeechStartSeconds is not { } start ||
            clip.MeasuredSpeechEndSeconds is not { } end || end <= start) return true;
        return hint.EndSeconds <= start || hint.StartSeconds >= Math.Max(end, clip.CueFrames?.SpeechTailEndSeconds ?? 0);
    }

    internal static bool SameEffect(SceneTimelineCue a, SceneTimelineCue b)
    {
        if (a.TrackKind != "audio" || b.TrackKind != "audio" || a.Kind != b.Kind)
            return false;
        static string Source(SceneTimelineCue cue)
        {
            var text = (cue.Prompt ?? cue.Label).Trim().ToLowerInvariant();
            if (System.Text.RegularExpressions.Regex.IsMatch(text, @"\b(?:foot)?steps?\b")) return "steps";
            if (text.Contains("chair") || text.Contains("cushion")) return "chair";
            if (System.Text.RegularExpressions.Regex.IsMatch(text, @"\brain(?:fall|ing)?\b")) return "rain";
            return text;
        }
        var sameTime = Math.Abs(a.StartMs - b.StartMs) <= 120;
        var overlappingBeds = a.Kind == "ambience"
            && Math.Min(a.StartMs + a.DurationMs, b.StartMs + b.DurationMs) > Math.Max(a.StartMs, b.StartMs);
        return (sameTime || overlappingBeds) && Source(a) == Source(b);
    }

    private static string NormalizeMode(string? mode) => (mode ?? "both").Trim().ToLowerInvariant() switch
    {
        "all" => "all",
        "speech" => "speech",
        "sfx" => "sfx",
        "music" => "music",
        _ => "both",
    };

    private static string? SelectVoiceFromDescription(string? voiceDescription, IReadOnlyList<SceneDirectorVoiceOption> voices)
    {
        if (string.IsNullOrWhiteSpace(voiceDescription) || voices.Count == 0) return null;
        var text = voiceDescription.ToLowerInvariant();
        if (text.Contains("whisper") || text.Contains("gentle") || text.Contains("soft"))
            return voices.FirstOrDefault(v => v.Id == "af_nicole")?.Id ?? voices[0].Id;
        if (text.Contains("deep") || text.Contains("narrator") || text.Contains("elder"))
            return voices.FirstOrDefault(v => v.Id == "am_michael")?.Id ?? voices[0].Id;
        if (text.Contains("male") || text.Contains("boy") || text.Contains("man"))
            return voices.FirstOrDefault(v => v.Id == "am_adam")?.Id ?? voices[0].Id;
        return voices.FirstOrDefault(v => v.Id == "af_heart")?.Id ?? voices[0].Id;
    }

    private static SceneClipTimelinePlan BuildDeterministicFallback(
        DirectorAudioClipInput clip,
        string shotPrompt,
        int durationSec,
        string mode,
        string? directorNote,
        string canonicalDialogue,
        SceneVisualCueReport? visualCues,
        IReadOnlyList<SceneCueTimeHint>? audioHints,
        IReadOnlyList<SceneCueTimeHint>? motionHints,
        IReadOnlyList<SceneDirectorEntityInfo> entities,
        IReadOnlyList<SceneDirectorVoiceOption> availableVoices,
        Dictionary<string, string> assignedSpeakerVoices)
    {
        var cues = new List<SceneTimelineCue>();
        var maxMs = Math.Max(1000L, (long)Math.Round(clip.DurationSeconds * 1000));
        var wantSpeech = mode is "all" or "both" or "speech";
        var wantSfx = mode is "all" or "both" or "sfx";

        if (wantSpeech && !string.IsNullOrWhiteSpace(canonicalDialogue))
        {
            long startMs = 1500;
            long durMs = Math.Min(3500, Math.Max(1200, maxMs - 500));
            if (clip.MeasuredSpeechStartSeconds is { } ws && clip.MeasuredSpeechEndSeconds is { } we && we > ws)
            {
                startMs = Math.Clamp((long)Math.Round(ws * 1000.0), 0, maxMs - 250);
                durMs = Math.Clamp((long)Math.Round((we - ws) * 1000.0), 250, maxMs - startMs);
            }
            else if (visualCues?.Cues.FirstOrDefault(c => c.Kind == "lip-sync") is { } lip)
            {
                startMs = Math.Clamp((long)Math.Round(lip.StartSeconds * 1000.0), 0, maxMs - 250);
                durMs = Math.Clamp((long)Math.Round((lip.EndSeconds - lip.StartSeconds) * 1000.0), 250, maxMs - startMs);
            }
            var character = entities.FirstOrDefault(e => string.Equals(e.Kind, "Character", StringComparison.OrdinalIgnoreCase));
            var speaker = character?.Name ?? "Speaker 1";
            var voice = assignedSpeakerVoices.TryGetValue(speaker, out var existing)
                ? existing
                : availableVoices[0].Id;
            assignedSpeakerVoices[speaker] = voice;
            var whisper = $"{directorNote} {shotPrompt}".Contains("whisper", StringComparison.OrdinalIgnoreCase)
                || string.Equals(voice, "af_nicole", StringComparison.OrdinalIgnoreCase);
            cues.Add(new SceneTimelineCue(
                "speech", 1, startMs, durMs,
                $"{speaker}: {canonicalDialogue}", "speech",
                canonicalDialogue, speaker, voice, "kokoro",
                ApplyDirectorVolumeHints(whisper ? 3.5 : 3.0, "speech", directorNote),
                clip.ClipSlot,
                new SceneTimelineSyncAnchor("speech-window", startMs, 0.85, "Director fallback grounded speech window", "Director")));
        }

        if (wantSfx)
        {
            cues.AddRange(BuildDeterministicSfxCues(
                clip, shotPrompt, maxMs, directorNote, visualCues, audioHints, motionHints));
        }

        return new SceneClipTimelinePlan(cues, $"Director fallback arranged {cues.Count} cue(s).");
    }

    private static List<SceneTimelineCue> BuildDeterministicSfxCues(
        DirectorAudioClipInput clip,
        string shotPrompt,
        long maxMs,
        string? directorNote,
        SceneVisualCueReport? visualCues,
        IReadOnlyList<SceneCueTimeHint>? audioHints,
        IReadOnlyList<SceneCueTimeHint>? motionHints)
    {
        var list = new List<SceneTimelineCue>();
        var hits = (visualCues?.Cues ?? [])
            .Where(c => SceneSoundEvidence.IsReliableHit(c) && c.StartSeconds * 1000 < maxMs)
            .Take(2)
            .ToList();
        foreach (var hit in hits)
        {
            var startMs = Math.Clamp((long)Math.Round(hit.StartSeconds * 1000.0), 0, maxMs - 250);
            var durMs = Math.Clamp((long)Math.Round((hit.EndSeconds - hit.StartSeconds) * 1000.0), 250, maxMs - startMs);
            var isAmb = hit.Description.Contains("ambience", StringComparison.OrdinalIgnoreCase) && durMs >= Math.Round(maxMs * 0.65);
            list.Add(new SceneTimelineCue(
                "audio", isAmb ? 3 : 2, startMs, durMs,
                (isAmb ? "Ambience: " : "SFX: ") + hit.Description,
                isAmb ? "ambience" : "sfx",
                hit.Description, null, null, "local-sfx",
                ApplyDirectorVolumeHints(isAmb ? -11.0 : -3.5, isAmb ? "ambience" : "sfx", directorNote),
                clip.ClipSlot,
                new SceneTimelineSyncAnchor("visual-cue", startMs, hit.Confidence, hit.Description, "Visual critic + Director")));
        }

        // If Vision Critic yielded no audible SFX, ground expectedSfx / audible shot beats against audio & motion bursts.
        if (!list.Any(c => c.Kind == "sfx"))
        {
            var discreteExpected = (clip.ExpectedSfx ?? [])
                .Where(s => !string.IsNullOrWhiteSpace(s)
                    && !OllamaSceneAudioEngineer.LooksLikeSilentCameraDirection(s)
                    && !s.Contains("ambience", StringComparison.OrdinalIgnoreCase))
                .Take(2)
                .ToList();
            var bursts = (audioHints ?? [])
                .Concat(motionHints ?? [])
                .Where(b => b.Strength >= 0.6 && b.StartSeconds * 1000 < maxMs)
                .Where(b => (b.EndSeconds - b.StartSeconds) * 1000.0 < maxMs * 0.72)
                .OrderByDescending(b => b.Strength)
                .Take(discreteExpected.Count)
                .OrderBy(b => b.StartSeconds)
                .ToList();

            for (var i = 0; i < discreteExpected.Count; i++)
            {
                var desc = discreteExpected[i].Trim();
                long startMs;
                long durMs;
                string syncMode;
                if (i < bursts.Count)
                {
                    startMs = Math.Clamp((long)Math.Round(bursts[i].StartSeconds * 1000.0), 0, maxMs - 300);
                    durMs = Math.Clamp((long)Math.Round((bursts[i].EndSeconds - bursts[i].StartSeconds) * 1000.0), 250, Math.Min(3500L, maxMs - startMs));
                    syncMode = "visual-cue";
                }
                else
                {
                    // Untimed suggestions alone cannot justify a hit at an arbitrary point.
                    // Review resolves this placeholder to an actual saved event or rejects it.
                    startMs = 0;
                    durMs = 500;
                    syncMode = "scene-memory";
                }
                list.Add(new SceneTimelineCue(
                    "audio", 2, startMs, durMs,
                    "SFX: " + desc, "sfx", desc, null, null, "local-sfx",
                    ApplyDirectorVolumeHints(-3.5, "sfx", directorNote),
                    clip.ClipSlot,
                    new SceneTimelineSyncAnchor(syncMode, startMs, i < bursts.Count ? 0.78 : 0, desc, "Director audio/motion safety net")));
            }
        }

        if (!list.Any(c => c.Kind == "ambience") && !string.IsNullOrWhiteSpace(shotPrompt))
        {
            var ambExpected = (clip.ExpectedSfx ?? []).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s) && s.Contains("ambience", StringComparison.OrdinalIgnoreCase));
            var ambDesc = !string.IsNullOrWhiteSpace(ambExpected)
                ? ambExpected!.Trim()
                : InferSettingAmbience(shotPrompt);
            if (!string.IsNullOrWhiteSpace(ambDesc))
            {
                list.Add(new SceneTimelineCue(
                    "audio", 3, 0, maxMs,
                    "Ambience: " + ambDesc, "ambience", ambDesc, null, null, "local-sfx",
                    ApplyDirectorVolumeHints(-11.0, "ambience", directorNote),
                    clip.ClipSlot,
                    new SceneTimelineSyncAnchor("scene-memory", 0, 0.7, ambDesc, "Director setting ambience")));
            }
        }

        return list;
    }

    private static string? InferSettingAmbience(string prompt)
    {
        // Only explicit environmental sources can sustain a bed.
        if (System.Text.RegularExpressions.Regex.IsMatch(prompt, @"\bbreeze\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "Gentle breeze";
        if (System.Text.RegularExpressions.Regex.IsMatch(prompt, @"\b(rainfall|raining|rain (?:taps|patters|falls|tapping))\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return "Soft steady rainfall";
        return null;
    }

    private static double ApplyDirectorVolumeHints(double baseDb, string role, string? directorNote)
    {
        if (string.IsNullOrWhiteSpace(directorNote)) return baseDb;
        var note = directorNote.ToLowerInvariant();
        var delta = 0.0;
        if (role == "speech")
        {
            if (note.Contains("louder speech") || note.Contains("louder voice") || note.Contains("louder dialogue") || note.Contains("speech higher"))
                delta += 1.5;
            else if (note.Contains("softer speech") || note.Contains("quieter speech"))
                delta -= 2.0;
            return Math.Clamp(baseDb + delta, -18.0, 6.0);
        }
        if (role == "music")
        {
            if (note.Contains("quieter music") || note.Contains("softer music") || note.Contains("lower background") || note.Contains("background lower"))
                delta -= 3.0;
            else if (note.Contains("louder music"))
                delta += 2.0;
            return Math.Clamp(baseDb + delta, -18.0, 0.0);
        }
        if (role == "ambience")
        {
            if (note.Contains("quieter ambience") || note.Contains("lower background") || note.Contains("background lower") || note.Contains("subtle ambience"))
                delta -= 3.0;
            return Math.Clamp(baseDb + delta, -18.0, -3.0);
        }
        if (note.Contains("louder sfx") || note.Contains("stronger sfx") || note.Contains("boost sfx"))
            delta += 2.0;
        else if (note.Contains("softer sfx") || note.Contains("quieter sfx") || note.Contains("subtle sfx"))
            delta -= 2.5;
        return Math.Clamp(baseDb + delta, -18.0, 4.0);
    }
}
