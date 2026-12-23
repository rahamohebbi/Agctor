using AgctorSDK.Core.SceneMemory;

namespace AgctorSDK.Host.Services.VideoWorkflow;

public sealed record SceneStarterReference(
    string Name,
    string Kind,
    IReadOnlyList<string> ReferenceImageIds,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Description = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? AssetId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? InstanceKey = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? VersionId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ImageAssetId = null);

public sealed record StartSceneVideoRun(string RequestId, string? WorkspaceId, string Prompt,
    int TotalSeconds = 30, int ClipSeconds = 15, string? Model = null, bool ReviewPlan = false, string? StoryMode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? AudioModel = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? SpeechLanguage = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ProjectId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? NarrationMode = null,
    /// <summary>1-based film slot for continue. Cynelo lands the new take here instead of appending past a stale slot.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? ReplaceClipIndex = null,
    /// <summary>Previous-clip media for continuity: <c>final</c> prefers New mix / improved audio-video; <c>original</c> uses the raw take. Continue defaults to final when omitted.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ContinuityMedia = null,
    /// <summary>With <see cref="ReplaceClipIndex"/>: true keeps film clips after that slot; omit/false asks Cynelo to trim from N onward (delete-from-here).</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? KeepLaterClips = null,
    /// <summary>Creator-supplied Characters, Things (Object), and Locations with uploaded reference photos attached in Agentic modal.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SceneStarterReference>? References = null,
    /// <summary>Optional Cynelo3D stage ID whose compiled 3D animation, camera trajectory, and sound cues this video sequence must mimic.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Stage3DStageId = null,
    /// <summary>Optional AGCTOR scene-stage-3d run ID linked via IGraphBridge and Scene Memory.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PeerStage3DRunId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? RetakeId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? DirectorMode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? FilmQuality = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? ReviewTakes = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? AllowDirectorRetake = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? RetakeInstruction = null);
public sealed record SceneStageWindow(double StartFraction, double EndFraction);
public sealed class SceneVideoState
{
    public List<SceneDirectorDecision> DirectorDecisions { get; set; } = [];
    public SceneDirectorProposal? DirectorProposal { get; set; }
    public SceneRetake? Retake { get; set; }
    public bool ResolvingSavedRetake { get; set; }
    // Stored with the run so process restarts never reset a retry budget.
    public int ServiceDeferrals { get; set; }
    public string? DeferredPhase { get; set; }
    public int AudioReviewAttempts { get; set; }
    public string? DeliveryCheck { get; set; }
    public string? VerifiedMixHash { get; set; }
    public StartSceneVideoRun Input { get; set; } = null!;
    public string Model { get; set; } = "";
    public bool UsesRuntimeDefaultModel { get; set; }
    public int MaxAttempts { get; set; } = 3;
    public string Instructions { get; set; } = "";
    public string WorkspaceRevision { get; set; } = "";
    public string Clarifications { get; set; } = "";
    public bool DialogueRepairAttempted { get; set; }
    // Null follows the script. An empty list is an explicit request for no speech.
    public string[]? DialogueOverride { get; set; }
    public SceneDialogueReview? DialogueReview { get; set; }
    public string? StoryId { get; set; }
    public string? StoryName { get; set; }
    public List<string> HumanNotes { get; set; } = [];
    public List<SceneVideoClip> Clips { get; set; } = [];
    public int Current { get; set; }
    public bool PlanReviewed { get; set; }
    public bool ProductionEnabled { get; set; }
    public string? ProjectId { get; set; }
    public string? FinalVideoUrl { get; set; }
    public SceneWorkspace? ReviewWorkspace { get; set; }
    public int ReviewIndex { get; set; }
    public ScenePlanProblem? PlanProblem { get; set; }
    public ScenePlanRecovery? PlanRecovery { get; set; }
    [System.Text.Json.Serialization.JsonInclude]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    internal ScenePromptCheckpoint? PlanCheckpoint { get; set; }
    public IReadOnlyList<SceneEntity> PlannedEntities { get; set; } = [];
    public bool AudioEnabled { get; set; }
    public bool SilenceAllAudio { get; set; }
    public ScenePendingAudioInstruction? PendingAudioInstruction { get; set; }
    public bool? PreviousContinuousMusic { get; set; }
    public SceneAudioPlan? AudioPlan { get; set; }
    public SceneAudioDraft? AudioDraft { get; set; }
    public SceneContinuityReport? AudioReview { get; set; }
    public string? AudioChoice { get; set; }
    public bool SpeechReviewEnabled { get; set; }
    public string? NarrationReturnPhase { get; set; }
    public bool RestoreOriginalNarration { get; set; }
    public string BackgroundMusic { get; set; } = "preserve";
    public string MusicProfile { get; set; } = "close";
    public SceneAudioMix? Mix { get; set; }
    public bool? MusicContinuity { get; set; }
    public string? BackgroundReturnPhase { get; set; }
    public string NarrationModel { get; set; } = "kokoro";
    /// <summary>ElevenLabs stability. Kokoro stores it and does not apply it.</summary>
    public double? NarrationSoftness { get; set; }
    /// <summary>Configured cloud voice id or a label. Kokoro stays af_heart.</summary>
    public string? NarrationAccent { get; set; }
    /// <summary>When set, replaces the measured pace for narration. Empty means match the original window.</summary>
    public double? NarrationPaceOverride { get; set; }
    public string ExpectedSpeechLanguage { get; set; } = "auto";
    /// <summary>Observed ending boundary of the immediately preceding clip in the film when continuing a story (Clip 1 of a continue run).</summary>
    public SceneBoundaryObservation? PriorFilmBoundary { get; set; }
    public SceneStageWindow? ReplacementStageWindow { get; set; }
    /// <summary>Total clips in the existing Cynelo film when the project is prepared.</summary>
    public int? FilmClipCount { get; set; }
    /// <summary>Observed opening/camera anchor of the kept clip immediately following a mid-film replacement (e.g. Clip 2 when replacing Clip 1, or Clip 3 when replacing Clip 2).</summary>
    public SceneFilmAnchor? NextFilmAnchor { get; set; }
    /// <summary>Entity IDs explicitly seeded from <see cref="StartSceneVideoRun.References"/> for this run.</summary>
    public List<string> StarterEntityIds { get; set; } = [];
    public bool ReferencesSeeded { get; set; }
    /// <summary>Recent non-poll phase transitions (phase:current:reviewIndex) used to detect tight phase loops.</summary>
    public List<string> RecentPhaseKeys { get; set; } = [];
    /// <summary>Last exception signature (phase:type:reason) to short-circuit repeated identical non-transient failures.</summary>
    public string? LastFailureSignature { get; set; }
    /// <summary>Consecutive count of the same failure signature in the current phase.</summary>
    public int RepeatedFailureCount { get; set; }
    /// <summary>Consecutive failed status observations while waiting, used for exponential backoff.</summary>
    public int WaitingObserveFailures { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SceneSetBlueprint>? VerifiedSetBlueprints { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SceneShotStaging>? VerifiedShotStagings { get; set; }
}
public sealed record SceneFilmAnchor(
    int FilmSlot,
    string? ShotId,
    string? Prompt,
    double? DurationSeconds,
    SceneBoundaryState? ObservedState,
    SceneCameraMotionEvidence? Camera,
    string? Model = null);
public sealed record RetakeFraming(bool Conflicts, string Direction);
public sealed class SceneVideoClip
{
    public string ShotId { get; set; } = "";
    public string Prompt { get; set; } = "";
    public int DurationSeconds { get; set; }
    public string Status { get; set; } = "planned";
    public ScenePerformance? Performance { get; set; }
    public ScenePromptPreview? Preview { get; set; }
    public bool BeforePromptsWereNull { get; set; }
    public string? VideoPrompt { get; set; }
    public bool AnatomyChecked { get; set; }
    public IReadOnlyList<SceneAnatomyObservation>? PendingAnatomy { get; set; }
    public string? RetakeInstruction { get; set; }
    public RetakeFraming? RetakeFraming { get; set; }
    public bool ProtectForeground { get; set; }
    public string? VideoUrl { get; set; }
    public string? LastFrameUrl { get; set; }
    public int RenderAttempt { get; set; } = 1;
    public DateTimeOffset? SubmittedAt { get; set; }
    public DateTimeOffset? LastQueuedAt { get; set; }
    public DateTimeOffset? WaitExtendedAt { get; set; }
    /// <summary>When the clip entered post-render saving/processing after the GPU renderer finished.</summary>
    public DateTimeOffset? FinalizingSinceAt { get; set; }
    public DateTimeOffset? LastCheckedAt { get; set; }
    public bool? LastCheckSucceeded { get; set; }
    public string? RendererStatus { get; set; }
    public string? ProviderJobId { get; set; }
    public SceneRenderReferences? References { get; set; }
    public SceneRenderProgress? Progress { get; set; }
    public ScenePlanDetails? PlanDetails { get; set; }
    public SceneContinuityReport? Continuity { get; set; }
    public Dictionary<string, string> CrewBrief { get; set; } = [];
    public List<FilmTake> Takes { get; set; } = [];
    public int? RecommendedAttempt { get; set; }
    public int? PendingTake { get; set; }
    public FilmScan? Scan { get; set; }
    public SceneBoundaryObservation? Boundary { get; set; }
    public bool BoundaryBypass { get; set; }
    public string? TransitionCorrection { get; set; }
    /// <summary>Structured Visual Critic review + optional creator notes used by Planner during visual-revise.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SceneVisualRevisionContext? VisualRevisionContext { get; set; }
    /// <summary>Creator words attached to “continue unverified”. They do not mark the ending observed.</summary>
    public string? BoundaryNote { get; set; }
    public int VisualRetries { get; set; }
    public bool Accepted { get; set; }
    public SceneSpeechReport? Speech { get; set; }
    public string? SpeechInstruction { get; set; }
    public string? ReplacesJobKey { get; set; }
    public int SpeechRetries { get; set; }
    public int ChecksVersion { get; set; }
    public bool VisualAccepted { get; set; }
    public bool SpeechAccepted { get; set; }
    public int VisualRechecks { get; set; }
    public bool EndingRechecked { get; set; }
    public int? DirectorRetakeAttempt { get; set; }
    public int SpeechRechecks { get; set; }
    public bool TimelinePrepared { get; set; }
    public bool? SpeechVerified { get; set; }
    public string? ExpectedSpeechText { get; set; }
    /// <summary>Dialogue Supervisor diagnosis: matched | hallucinated-speech | mismatched-dialogue | uncertain | repaired-vocal-strip | repaired-adr.</summary>
    public string? SpeechDiagnosis { get; set; }
    /// <summary>True when Voice Actor strips unintended hallucinated vocals via RoFormer while preserving the background bed.</summary>
    public bool StripOriginalVocals { get; set; }
    /// <summary>True when creator requested removing all audio (both speech and background) for this clip.</summary>
    public bool MuteAllAudio { get; set; }
    /// <summary>True when creator requested removing background music/SFX while preserving speech for this clip.</summary>
    public bool RemoveBackgroundAudio { get; set; }
    public bool AudioReviewRequired { get; set; }
    // Explicit human disposition; a planned replacement is not evidence of verified speech.
    public string? AudioDecision { get; set; }
    public SceneAudioDraft? AudioPreview { get; set; }
    public SceneContinuityReport? AudioPreviewReview { get; set; }
    public string? ApprovedAudioVersion { get; set; }
    /// <summary>Explicitly keeps the clip's original audio when per-clip soundtrack processing fails.</summary>
    public bool KeepOriginalAudio { get; set; }
    public string? NarrationText { get; set; }
    // Version zero preserves the request body of already-submitted legacy takes.
    public int NativeSpeechVersion { get; set; }
    /// <summary>Timestamped visual cues (lip-sync onset, action hits) observed by Visual Critic.</summary>
    public SceneVisualCueReport? VisualCues { get; set; }
    /// <summary>Multi-track audio (1..3) and speech (1..3) cues arranged by Audio Engineer from Visual Critic cues.</summary>
    public SceneClipTimelinePlan? TimelineCues { get; set; }
}
public sealed record SceneVisualRevisionContext(
    string Summary,
    IReadOnlyList<string> Concerns,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? CreatorNotes = null);
public sealed record SceneVideoPlan(IReadOnlyList<string> Clips, string? Question = null, IReadOnlyList<string>? Choices = null);
public interface ISceneVideoPlanner
{
    Task<SceneVideoPlan> PlanAsync(SceneWorkspace workspace, SceneVideoState state, IReadOnlyList<int> durations, CancellationToken ct);

    /// <summary>
    /// Rewrites a single clip's shot prompt using the Visual Critic's review and optional creator direction
    /// so the regenerated take directly resolves visual/camera/continuity defects and improves visual quality.
    /// </summary>
    Task<string> ReviseVisualPromptAsync(
        SceneWorkspace workspace,
        SceneVideoState state,
        SceneVideoClip clip,
        SceneVisualRevisionContext feedback,
        CancellationToken ct)
    {
        var directives = new List<string>();
        if (!string.IsNullOrWhiteSpace(feedback.Summary)) directives.Add(feedback.Summary.Trim());
        if (feedback.Concerns is { Count: > 0 })
            directives.AddRange(feedback.Concerns.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()));
        if (!string.IsNullOrWhiteSpace(feedback.CreatorNotes)) directives.Add(feedback.CreatorNotes.Trim());
        if (directives.Count == 0) return Task.FromResult(clip.Prompt);
        var addendum = " Visual and camera refinement: " + string.Join(" ", directives);
        var combined = (clip.Prompt.Trim() + addendum).Trim();
        return Task.FromResult(combined.Length <= 6000 ? combined : combined[..6000]);
    }
}

/// <summary>A provider bridge must make EnsureAsync idempotent for the supplied key and identical inputs.</summary>
public interface ISceneVideoRenderer
{
    bool IsConfigured { get; }
    Task<SceneRenderJob> EnsureAsync(string key, SceneRenderRequest request, CancellationToken ct);
    Task<SceneRenderJob> GetAsync(string key, CancellationToken ct);
    Task<SceneRenderJob> ResetAsync(string key, CancellationToken ct) =>
        throw new SceneRenderInterventionException("The renderer needs an update before this clip can be restarted.", "reset_unsupported");
}
public sealed record SceneRenderRequest(string RunId, string WorkspaceId, string ShotId, int ClipNumber,
    int ClipCount, int DurationSeconds, string Prompt, string? FirstFrameUrl,
    string? StoryId = null, string? ExpectedRevision = null, string? PreviousJobKey = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? StoryMode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ProjectId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ReplacesJobKey = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? SpeechInstruction = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? BoundaryInstruction = null,
    /// <summary>When set, Cynelo chains from final mix / improved media for the previous film clip.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ContinuityMedia = null,
    /// <summary>1-based film slot this take must occupy (usually equals ReplaceClipIndex for the first clip of a continue).</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? ReplaceClipIndex = null,
    /// <summary>When true with ReplaceClipIndex, keep later film clips; omit/false means trim from the slot onward.</summary>
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? KeepLaterClips = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? RelaxClosingAnchor = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? ProtectForeground = null);
public sealed record SceneRenderJob(string Id, string Status, string? VideoUrl = null, string? LastFrameUrl = null,
    string? Error = null, SceneRenderReferences? References = null, SceneRenderProgress? Progress = null);
public sealed record SceneRenderReferences(int Selected, int Available, int Designs);
public sealed record SceneRenderProgress(int? Percent, string Stage, string? Detail, DateTimeOffset? UpdatedAt, bool Estimated = true);
public sealed class SceneVideoOptions
{
    public string? StorePath { get; set; }
    public bool WorkerEnabled { get; set; } = true;
    // Independent leased runs only. The studio still owns GPU admission.
    public int MaxConcurrentRuns { get; set; } = 2;
    /// <summary>Trusted server configuration, never a URL accepted from a run prompt.</summary>
    public string? RendererBaseUrl { get; set; } = "http://127.0.0.1:5080/api/agctor/render";
    public int PollSeconds { get; set; } = 5;
    public int WaitingPollSeconds { get; set; } = 30;
    public int RenderTimeoutMinutes { get; set; } = 45;
    /// <summary>Maximum minutes to wait once the renderer finished and Cynelo is saving/processing the clip before prompting the user.</summary>
    public int FinalizingTimeoutMinutes { get; set; } = 5;
    /// <summary>Initial planner budget. During shot review, each newly verified milestone renews this window.</summary>
    public double PlanCheckTimeoutSeconds { get; set; } = 420;
}

/// <summary>Idempotent story provisioning in the configured rendering studio; no media generation.</summary>
public interface ISceneVideoStoryGateway
{
    Task<SceneVideoStory> EnsureAsync(string key, string name, CancellationToken ct);
    Task<IReadOnlyList<SceneVideoStory>> ListAsync(CancellationToken ct);
}
public sealed record SceneVideoStory(string WorkspaceId, string StoryId, string Name);

public sealed record ScenePlanDetails(IReadOnlyList<ScenePlanEntity> Participants, IReadOnlyList<ScenePlanReference> References);
public sealed record ScenePlanEntity(string Name, string Kind);
public sealed record ScenePlanReference(string Name, string DesignId, IReadOnlyList<string> ImageIds, string? PortraitId);
public sealed record SceneContinuityReport(string Status, string Summary, IReadOnlyList<string> Concerns,
    SceneBoundaryState? Ending = null, string? TransitionStatus = null, string? Model = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, FilmFinding>? Findings = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] FilmFinding? CreatorCheck = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SceneHandObservation? HandCheck = null);
public sealed record SceneBoundaryFrames(IReadOnlyList<string> Frames, IReadOnlyList<double> Seconds)
{
    public bool Valid() => Frames is { Count: 3 } && Seconds is { Count: 3 } &&
        Frames.All(f => !string.IsNullOrWhiteSpace(f) && f.Length <= 8_000_000) &&
        Seconds.All(t => double.IsFinite(t) && t >= 0) && Seconds[0] < Seconds[1] && Seconds[1] < Seconds[2];
}
public sealed record FilmDesign(string Label, string Image);
public sealed record SceneVideoEvidence(IReadOnlyList<string> Frames, string? PreviousFrame = null, bool PreviousExpected = false,
    SceneBoundaryFrames? Opening = null, SceneBoundaryFrames? Ending = null, SceneBoundaryFrames? PreviousEnding = null, double? DurationSeconds = null,
    SceneMotionSummary? EndingMotion = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SceneCameraMotionEvidence? OpeningCamera = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SceneCameraMotionEvidence? EndingCamera = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SceneCameraMotionEvidence? PreviousEndingCamera = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? NextFrame = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool NextExpected = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SceneBoundaryFrames? NextOpening = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SceneCameraMotionEvidence? NextOpeningCamera = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SceneBoundaryFrames? Interior = null,
    FilmScan? Scan = null, bool QualityEnabled = false, IReadOnlyList<FilmDesign>? Designs = null, int ExpectedDesigns = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SceneHandGraph? HandContacts = null)
{
    public bool HasValidEnding() => Ending?.Valid() == true &&
        (DurationSeconds is not { } duration || double.IsFinite(duration) && Ending.Seconds[^1] <= duration);
}
public sealed record SceneAnchorEvidence(
    int Slot,
    double DurationSeconds,
    string? Prompt,
    string? SceneTakeId,
    IReadOnlyList<string> Frames,
    SceneBoundaryFrames? Opening = null,
    SceneBoundaryFrames? Ending = null,
    SceneCameraMotionEvidence? OpeningCamera = null,
    SceneCameraMotionEvidence? EndingCamera = null);
/// <summary>Frame-difference of the three ending stills. Not optical flow.</summary>
public sealed record SceneMotionSummary(double Change, string Direction, bool Consistent);
public sealed record SceneRetake(string ShotId, string? PreviousShotId, string? PreviousKey,
    string? NextShotId, int Seconds, double StartFraction, double EndFraction, string? TakeId = null);
public sealed record SceneVideoProject(string ProjectId, bool? ContinuousMusic = null, int? FilmClipCount = null,
    SceneRetake? Retake = null);
public sealed record SceneVideoDelivery(string VideoUrl);
/// <summary>Idempotent studio operations, invoked only by leased specialist actors.</summary>
public interface ISceneVideoProduction
{
    Task<SceneAnatomyImage[]> AnatomyEvidenceAsync(string runId, SceneAnatomyRequest request, CancellationToken ct)
        => Task.FromResult(Array.Empty<SceneAnatomyImage>());
    Task<SceneVideoProject> RecoverRetakeAsync(string runId, string storyId, string name, string projectId,
        int slot, int seconds, int filmClipCount, CancellationToken ct) => throw new NotSupportedException("Update the studio to resume this replacement.");
    Task<SceneVideoProject> EnsureRetakeAsync(string runId, string storyId, string name, string projectId,
        int slot, string retakeId, CancellationToken ct) => throw new NotSupportedException("Studio retakes are unavailable.");
    Task<SceneVideoProject> EnsureProjectAsync(string runId, string storyId, string mode, string name, CancellationToken ct,
        string? projectId = null, int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null);
    Task<SceneVideoEvidence> EvidenceAsync(string key, CancellationToken ct);
    Task<SceneVideoEvidence> FilmEvidenceAsync(string key, bool recheck, CancellationToken ct) => EvidenceAsync(key, recheck, ct);
    Task<bool> SelectTakeAsync(string key, string selected, CancellationToken ct) => Task.FromResult(false);
    /// <summary>Recheck shifts the ending samples inside the same window. The default repeats the unshifted read.</summary>
    Task<SceneVideoEvidence> EvidenceAsync(string key, bool recheck, CancellationToken ct) => EvidenceAsync(key, ct);
    Task<SceneVideoDelivery> FinishAsync(string runId, string projectId, IReadOnlyList<string> keys, CancellationToken ct,
        int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null);
    Task<SceneAudioDraft> PrepareAudioAsync(string runId, string projectId, IReadOnlyList<string> keys, SceneAudioPlan plan, CancellationToken ct,
        int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) => throw new NotSupportedException("Audio production is not configured.");
    Task<SceneAudioDraft> PrepareClipAudioAsync(string runId, string projectId, IReadOnlyList<string> keys, SceneAudioPlan plan, CancellationToken ct,
        int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) => throw new NotSupportedException("Clip audio production is not configured.");
    Task<SceneVideoDelivery> FinishAudioAsync(string runId, string projectId, IReadOnlyList<string> keys, string choice, CancellationToken ct,
        int? replaceClipIndex = null, string? continuityMedia = null, bool? keepLaterClips = null) => throw new NotSupportedException("Audio production is not configured.");
    Task<SceneVideoDelivery> FinishVerifiedAsync(string runId, string projectId, IReadOnlyList<string> keys,
        string reviewedHash, CancellationToken ct, int? replaceClipIndex, string? continuityMedia, bool? keepLaterClips) =>
        throw new NotSupportedException("The studio cannot deliver a versioned mix.");
    Task<bool> MatchingMusicAvailableAsync(CancellationToken ct) => Task.FromResult(false);
    Task<IReadOnlyList<string>> NarrationModelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(["kokoro"]);
    Task<SceneSpeechReport> InspectSpeechAsync(string key, CancellationToken ct) => throw new NotSupportedException("Speech inspection is not configured.");
    Task<SceneCueFrames?> CueFramesAsync(string key, CancellationToken ct) => Task.FromResult<SceneCueFrames?>(null);
    Task<SceneAnchorEvidence?> AnchorEvidenceAsync(string runId, string projectId, int filmSlot, string? continuityMedia, CancellationToken ct) => Task.FromResult<SceneAnchorEvidence?>(null);
    Task SyncTimelineAsync(string runId, SceneTimelineSyncRequest request, CancellationToken ct) => Task.CompletedTask;
    Task SyncRequiredTimelineAsync(string runId, SceneTimelineSyncRequest request, CancellationToken ct) =>
        SyncTimelineAsync(runId, request, ct);
}
public sealed record SceneCueTimeHint(double StartSeconds, double EndSeconds, double Strength = 0.8);
public sealed record SceneCueFrames(
    IReadOnlyList<string> Frames,
    IReadOnlyList<double> Seconds,
    double DurationSeconds,
    IReadOnlyList<SceneCueTimeHint>? AudioEvents = null,
    IReadOnlyList<SceneCueTimeHint>? VisualMotionWindows = null,
    IReadOnlyList<string>? SpeechFrames = null,
    IReadOnlyList<double>? SpeechSeconds = null,
    double? SpeechHintStartSeconds = null,
    double? SpeechHintEndSeconds = null,
    double? SpeechTailEndSeconds = null);
public sealed record SceneVisualCue(double StartSeconds, double EndSeconds, string Kind, string Subject, string Description, double Confidence = 0.8);
public sealed record SceneVisualCueReport(IReadOnlyList<SceneVisualCue> Cues, string Summary, string? Model = null);
public sealed record SceneTimelineSyncAnchor(string Mode, long ObservedMs, double Confidence, string? Description = null, string? VerifiedBy = null);
public sealed record SceneTimelineCue(string TrackKind, int TrackIndex, long StartMs, long DurationMs, string Label, string Kind,
    string? Prompt = null, string? Speaker = null, string? Voice = null, string? Model = null, double GainDb = 0, int? ClipSlot = null, SceneTimelineSyncAnchor? SyncAnchor = null);
public sealed record SceneClipTimelinePlan(IReadOnlyList<SceneTimelineCue> Cues, string Summary, string? VisualSyncNotes = null);
public sealed record SceneTimelineSyncRequest(string ProjectId, int? ClipSlot, IReadOnlyList<SceneTimelineCue> Cues, bool ReplaceClipCues = true, bool RenderMix = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? RemoveTrackKinds = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ClearAllClips = false);
public sealed record SceneAudioPlan(bool ContinuousMusic, string Summary, string? Separator = null, SceneNarrationPlan? Narration = null, IReadOnlyList<SceneAudioApproval>? Approved = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? BackgroundMusic = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SceneAudioMix? Mix = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? MusicProfile = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool SilenceAll = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ClipAudioModes = null);
public sealed record SceneAudioInstructionPlan(string Action, string Scope, string Summary);
public sealed record ScenePendingAudioInstruction(string Action, string Scope, string Summary, string ReturnKind);
public sealed record SceneAudioMix(double SpeechDb = 0, double MusicDb = 0);
public sealed record SceneAudioApproval(int ClipNumber, string Version);
public sealed record SceneNarrationPlan(string Model, string Voice, string Language, IReadOnlyList<string> Scripts,
    IReadOnlyList<SceneNarrationWindow>? Windows = null, double? Softness = null, string? Accent = null);
/// <summary>Where and how long this clip’s narration should sit. Speed is applied by the narrator from the target, unless PaceOverride is set.</summary>
public sealed record SceneNarrationWindow(double? TargetSeconds = null, double StartSeconds = 0.2, double? PaceOverride = null);
public sealed record SceneSpeechWord(string Text, double StartSeconds, double EndSeconds);
/// <summary>
/// Status is language/transcript evidence. TimingStatus is word clocks only:
/// ready (words present), untimed (finished pass, no usable clocks), unavailable (timing failed),
/// skipped (person continued without clocks — durable, do not re-prompt).
/// </summary>
public sealed record SceneSpeechReport(string Status, string? Language, double Confidence, string Transcript, string Summary,
    IReadOnlyList<SceneSpeechIssue>? Issues = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SceneSpeechWord>? Words = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? TimingStatus = null);
// UTF-16 offsets into the original transcript. Zero length denotes missing expected words.
public sealed record SceneSpeechIssue(int Start, int Length, string Reason);
public sealed record SceneSpeechUnderstanding(bool Understood, IReadOnlyList<SceneSpeechIssue> Issues, bool Available = true);
public sealed record SceneAudioDraft(bool ImprovedAvailable, string Summary, System.Text.Json.JsonElement Evidence, string? PreviewVersion = null, string? MixHash = null);
public sealed record SceneDirectorVoiceOption(string Id, string Label, string Model, string? Style = null);
public sealed record SceneDirectorEntityInfo(string Id, string Name, string Kind, string? VoiceDescription = null);
public sealed record SceneDirectorClipContext(
    string StoryPrompt,
    string ClipPrompt,
    int ClipSlot,
    int ClipCount,
    int DurationSeconds,
    string Mode,
    string? DirectorNote,
    SceneVisualCueReport? VisualCues,
    SceneSpeechReport? MeasuredSpeech,
    IReadOnlyList<SceneCueTimeHint>? AudioEvents,
    IReadOnlyList<SceneCueTimeHint>? VisualMotionWindows,
    IReadOnlyList<SceneDirectorEntityInfo> Entities,
    IReadOnlyList<SceneDirectorVoiceOption> AvailableVoices,
    IReadOnlyDictionary<string, string> AssignedSpeakerVoices,
    string? ExpectedSpeechText = null,
    string? PreviousMusicDescription = null,
    bool ContinuousMusic = false,
    bool MusicAvailable = false,
    IReadOnlyList<string>? ExpectedSfx = null,
    ScenePerformance? Performance = null, IReadOnlyList<SpeechTransition>? PreviousSpeech = null,
    string? PreviousAmbience = null);

public interface ISceneAudioEngineer
{
    Task<IReadOnlyList<string>> NarrationAsync(string prompt, string model, IReadOnlyList<SceneVideoClip> clips, CancellationToken ct) => throw new NotSupportedException("Narration planning is not configured.");
    Task<SceneAudioPlan> PlanAsync(string prompt, string model, CancellationToken ct);
    Task<SceneContinuityReport> ReviewAsync(string prompt, string model, SceneAudioDraft draft, CancellationToken ct);
    Task<bool> SpeechUnderstoodAsync(string prompt, string model, SceneSpeechReport speech, CancellationToken ct) => Task.FromResult(false);
    async Task<SceneSpeechUnderstanding> ReviewSpeechAsync(string prompt, string model, SceneSpeechReport speech, CancellationToken ct) =>
        new(await SpeechUnderstoodAsync(prompt, model, speech, ct), []);
    Task<string> SpeechLanguageAsync(string prompt, string model, CancellationToken ct) => Task.FromResult("unknown");
    Task<SceneClipTimelinePlan?> ArrangeTimelineAsync(string storyPrompt, string clipPrompt, int durationSeconds,
        SceneVisualCueReport? visualCues, SceneSpeechReport? measuredSpeech, string model, CancellationToken ct,
        string? expectedSpeechText = null, string? previousMusicDescription = null, bool continuousMusic = false) =>
        Task.FromResult<SceneClipTimelinePlan?>(null);
    Task<SceneClipTimelinePlan?> ArrangeDirectorClipAsync(SceneDirectorClipContext context, string model, CancellationToken ct) =>
        ArrangeTimelineAsync(
            context.StoryPrompt,
            context.ClipPrompt,
            context.DurationSeconds,
            context.VisualCues,
            context.MeasuredSpeech,
            model,
            ct,
            context.ExpectedSpeechText,
            context.PreviousMusicDescription,
            context.ContinuousMusic);
    Task<SceneAudioInstructionPlan> InterpretInstructionAsync(string instruction, string questionKind, string storyPrompt,
        int clipNumber, int clipCount, string model, CancellationToken ct) =>
        Task.FromResult(new SceneAudioInstructionPlan("none", "current-clip", "No audio track edit requested."));
}
public interface ISceneVideoCritic
{
    Task<SceneAnatomyFinding[]> InspectAnatomyAsync(SceneAnatomySubject[] cast, SceneAnatomyImage[] images,
        CancellationToken ct) => Task.FromResult(Array.Empty<SceneAnatomyFinding>());
    Task<RetakeFraming?> CheckRetakeFramingAsync(string instruction, SceneBoundaryFrames opening, CancellationToken ct) =>
        Task.FromResult<RetakeFraming?>(null);
    Task<SceneContinuityReport> CheckAsync(string prompt, SceneVideoEvidence current, SceneVideoEvidence? previous, CancellationToken ct);
    Task<SceneContinuityReport> InspectEndingAsync(string prompt, SceneVideoEvidence evidence, CancellationToken ct) =>
        CheckAsync(prompt, evidence, null, ct);
    Task<SceneBoundaryState?> InspectOpeningAsync(string? prompt, SceneBoundaryFrames opening, SceneCameraMotionEvidence? openingCamera, CancellationToken ct) =>
        Task.FromResult<SceneBoundaryState?>(null);
    Task<SceneVisualCueReport> InspectCuesAsync(string prompt, SceneCueFrames cueFrames, string? expectedDialogue, CancellationToken ct) =>
        Task.FromResult(new SceneVisualCueReport([], "Visual cue timing was not configured."));
}
