using System.ComponentModel.DataAnnotations;
using AgctorSDK.Core.SceneMemory;

namespace AgctorSDK.Host.Models.SceneMemory;

public sealed record SaveCharacterAnatomyRequest([Required, StringLength(128)] string ExpectedRevision,
    [StringLength(300)] string? Anatomy);

public sealed record RewriteSceneVideoRequest([Required, StringLength(128)] string ExpectedRevision,
    [Required, StringLength(32000)] string Prompt, [Required, StringLength(2000)] string Instruction,
    [StringLength(200)] string? Model = null);

// Public JSON contracts for the Scene Memory v1 surface. Consumers need HTTP/JSON only.
public sealed record ConnectStoryRequest(
    [Required, StringLength(100)] string Name,
    [Required, StringLength(100)] string Application,
    [Required, StringLength(200)] string ProjectId,
    [Required, StringLength(200)] string StoryId,
    [StringLength(100)] string? WorkspaceId = null);

public sealed record SyncStudioRequest(
    [Required, StringLength(200)] string AssetId,
    [Range(1, long.MaxValue)] long Version,
    [Required, StringLength(100)] string Name,
    [Required] string Kind,
    Dictionary<string, string>? Defaults = null,
    [StringLength(100)] string? EntityId = null);

public sealed record InterpretSceneRequest(
    [Required, StringLength(12000)] string Prompt,
    [StringLength(100)] string? ShotName = null,
    [StringLength(100)] string? SceneName = null,
    [Range(0.1, 3600)] double? DurationSeconds = null,
    [StringLength(200)] string? Model = null,
    [StringLength(128)] string? ExpectedRevision = null);

public sealed record EditScenePreviewRequest([Required] ScenePromptExtraction Extraction);

public sealed record SceneMemoryWorkspaceResponse(string Id, string Name, string Revision,
    SceneWorkspaceConnection? Connection, IReadOnlyList<SceneEntity> Entities, long LatestSequence);

public sealed record SceneMemoryPreviewResponse(ScenePromptPreview Preview, SceneMemoryWorkspaceResponse Proposed,
    IReadOnlyList<SceneFact> ProposedChanges);

public sealed record SceneMemoryCapabilitiesResponse(string ApiVersion, string[] StudioKinds,
    bool PersistentJobs, int PreviewLifetimeMinutes, string[] Features);

public sealed record SceneFilmMusicProfile(
    string EntityId,
    string Theme,
    string MusicPrompt,
    string? Instruments = null,
    string? Mood = null,
    string? Tempo = null,
    string? MusicalArc = null,
    long StartMs = 0,
    long DurationMs = 0,
    string VocalPolicy = "instrumental");

public sealed record SceneTimelineResponse(string WorkspaceId, string Revision,
    IReadOnlyList<SceneEntity> Entities, IReadOnlyList<SceneTimelineShot> Shots,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SceneFilmMusicProfile? FilmMusic = null);

public sealed record SceneTimelineShot(string Id, int Order, string SceneName, string ShotName, string Prompt,
    double? DurationSeconds, long FirstSequence, long LastSequence, IReadOnlyList<string> IntroducedEntityIds,
    IReadOnlyList<SceneTimelineDelta> Changes, IReadOnlyList<SceneFact> Events, IReadOnlyList<SceneFact> StateAfter, SceneShotDesignReview Designs,
    IReadOnlyList<SceneEntity>? Participants = null, IReadOnlyList<SceneTimedEvent>? TimedEvents = null, ScenePerformance? Performance = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? RetakeInstruction = null);

public sealed record SceneTimelineDelta(string EntityId, string Property, SceneFact? Before, SceneFact? After);

public sealed record SceneContinuityResponse(string WorkspaceId, string Revision, IReadOnlyList<SceneEntity> Entities,
    IReadOnlyList<SceneFact> CurrentFacts, string? PreviousShotId, string? PreviousShotName);
public sealed record PrepareSceneVideoRequest([Required, StringLength(128)] string ExpectedRevision,
    [MaxLength(512)] string[]? FilmPrefixShotIds = null, bool ProtectForeground = false);
public sealed record SceneVideoPromptResponse(string WorkspaceId, string Revision, string ShotId, string ShotName,
    double? DurationSeconds, string Prompt, IReadOnlyList<SceneEntity> Entities, IReadOnlyList<SceneFact> StateBefore,
    IReadOnlyList<SceneFact> StateAfter, IReadOnlyList<string> Notices,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? FilmPrompt = null);

public sealed record ChangeSceneDesignRequest([Required, StringLength(128)] string ExpectedRevision,
    [StringLength(200)] string? InstanceKey = null, SyncStudioRequest? Design = null);

/// <summary>Explicit simulation inputs; AGCTOR cannot read Cynelo's active film or selected images.</summary>
public sealed record SimulateSceneVideoRequest(
    [Required, StringLength(128)] string ExpectedRevision,
    [Range(0, 10000)] int ExistingClips = 0,
    [Range(1, 15)] int? DurationSeconds = null,
    string[]? ReferenceLabels = null);

public sealed record SceneVideoPromptSimulationResponse(SceneVideoPromptResponse Handoff,
    string Formatter, int ExistingClips, int ClipSlot, int TargetSeconds, int ModelSeconds,
    string Workflow, string[] ReferenceLabels, string ContinuationPrompt, string ModelPrompt, string[] Warnings);

public sealed record SaveSceneTimedEventRequest([Required, StringLength(128)] string ExpectedRevision, [Required] SceneTimedEvent Event);

public sealed record AnalyzeShotCueHintInput(double StartSeconds, double EndSeconds, double Strength = 0.8);

public sealed record AnalyzeShotCueFramesInput(
    [Required] IReadOnlyList<string> Frames,
    [Required] IReadOnlyList<double> Seconds,
    [Range(0.2, 3600)] double DurationSeconds,
    IReadOnlyList<AnalyzeShotCueHintInput>? AudioEvents = null,
    IReadOnlyList<AnalyzeShotCueHintInput>? VisualMotionWindows = null,
    IReadOnlyList<string>? SpeechFrames = null,
    IReadOnlyList<double>? SpeechSeconds = null,
    double? SpeechHintStartSeconds = null,
    double? SpeechHintEndSeconds = null,
    double? SpeechTailEndSeconds = null);

public sealed record AnalyzeShotCuesRequest(
    [Required, StringLength(128)] string ExpectedRevision,
    [Required] AnalyzeShotCueFramesInput CueFrames,
    [StringLength(200)] string? TakeId = null,
    [StringLength(4000)] string? ExpectedDialogue = null,
    IReadOnlyList<string>? ExpectedSfx = null,
    double? MeasuredSpeechStartSeconds = null,
    double? MeasuredSpeechEndSeconds = null,
    [StringLength(4000)] string? MeasuredSpeechTranscript = null);

public sealed record AnalyzeShotCuesResponse(
    SceneTimelineResponse Timeline,
    int SavedDialogueCount,
    int SavedSfxCount,
    string Summary);

public sealed record DirectorAudioVoiceOptionInput(string Id, string Label, string Model, string? Style = null);

public sealed record DirectorAudioClipInput(
    [Range(1, 500)] int ClipSlot,
    [Required, StringLength(200)] string ShotId,
    [StringLength(200)] string? TakeId = null,
    [Range(0.2, 3600)] double DurationSeconds = 5.0,
    AnalyzeShotCueFramesInput? CueFrames = null,
    [StringLength(4000)] string? ExpectedDialogue = null,
    IReadOnlyList<string>? ExpectedSfx = null,
    double? MeasuredSpeechStartSeconds = null,
    double? MeasuredSpeechEndSeconds = null,
    [StringLength(4000)] string? MeasuredSpeechTranscript = null);

public sealed record DirectorAudioRequest(
    [Required, StringLength(128)] string ExpectedRevision,
    [StringLength(32)] string Mode = "both",
    [Required] IReadOnlyList<DirectorAudioClipInput> Clips = null!,
    [StringLength(2000)] string? DirectorNote = null,
    IReadOnlyList<DirectorAudioVoiceOptionInput>? AvailableVoices = null,
    bool MusicAvailable = false,
    bool ForceRedetect = false,
    [StringLength(128)] string? TraceRunId = null);

public sealed record DirectorAudioPlannedCue(
    int ClipSlot,
    string TrackKind,
    int TrackIndex,
    long ClipLocalStartMs,
    long DurationMs,
    string Kind,
    string Label,
    string Prompt,
    string? Speaker,
    string? Voice,
    string Model,
    double GainDb,
    string? SyncMode,
    string? SyncDescription,
    string? VerifiedBy,
    string ShotId,
    string ShotName,
    SpeechTransition? SpeechTransition = null);

public sealed record DirectorAudioClipSummary(
    int ClipSlot,
    string ShotId,
    string ShotName,
    int CueCount,
    IReadOnlyList<string> AgentSteps,
    string Summary);

public sealed record DirectorAudioResponse(
    SceneTimelineResponse Timeline,
    string Mode,
    IReadOnlyList<DirectorAudioClipSummary> Clips,
    IReadOnlyList<DirectorAudioPlannedCue> Cues,
    string Summary,
    IReadOnlyList<string> Notices,
    string? TraceRunId = null);

public sealed record UpdateShotPromptRequest(
    [Required, StringLength(128)] string ExpectedRevision,
    [Required, StringLength(12000)] string Prompt);

public sealed record AiFixClipSummaryInput(
    [Range(1, 500)] int ClipSlot,
    [Range(1, 3600)] int DurationSeconds,
    string? ShotId = null,
    string? ShotName = null,
    int SpeechSegmentCount = 0,
    int AudioSegmentCount = 0,
    IReadOnlyList<string>? SpeechLabels = null,
    IReadOnlyList<string>? AudioLabels = null);

public sealed record AiFixPlanRequest(
    [Required, StringLength(6000)] string Instruction,
    int? ClipSlot = null,
    IReadOnlyList<AiFixClipSummaryInput>? Clips = null,
    bool SpeechAvailable = true,
    bool MusicAvailable = false,
    [StringLength(200)] string? Model = null);

public sealed record AiFixSceneMemoryEdit(
    string Id,
    string Action,
    int? ClipSlot,
    string? ShotId,
    string? ShotName,
    string Summary,
    string? Dialogue = null,
    string? Speaker = null,
    long? StartMs = null,
    long? EndMs = null,
    string? NewPrompt = null,
    string? PreviousPrompt = null);

public sealed record AiFixTimelineAction(
    string Id,
    string Action,
    int? ClipSlot,
    string Summary,
    string? Mode = null,
    string? Prompt = null,
    string? Speaker = null,
    long? StartMs = null,
    long? DurationMs = null,
    bool StripVocals = false);

public sealed record AiFixVideoAction(
    string Id,
    string Action,
    int ClipSlot,
    int DurationSeconds,
    string Summary,
    string Prompt,
    bool KeepLaterClips = true);

public sealed record ComposeFilmMusicClipInput(
    [Range(1, 500)] int ClipSlot,
    string? ShotId = null,
    string? ShotName = null,
    [Range(0.2, 3600)] double DurationSeconds = 15.0,
    string? DialogueSummary = null,
    string? SfxSummary = null);

public sealed record ComposeFilmMusicRequest(
    [Required, StringLength(128)] string ExpectedRevision,
    IReadOnlyList<ComposeFilmMusicClipInput>? Clips = null,
    long? StartMs = null,
    long? DurationMs = null,
    [StringLength(2000)] string? Direction = null,
    bool UpdateSceneMemory = false,
    [StringLength(64)] string? TraceRunId = null);

public sealed record ComposeFilmMusicResponse(
    SceneTimelineResponse Timeline,
    SceneFilmMusicProfile Profile,
    DirectorAudioPlannedCue Cue,
    IReadOnlyList<int> CoveredClipSlots,
    bool SavedToSceneMemory,
    bool CreatedInSceneMemory,
    bool UsedAi,
    string Summary,
    string? TraceRunId = null);

public sealed record AiFixPlanResponse(
    bool UsedAi,
    string Revision,
    string Summary,
    IReadOnlyList<AiFixSceneMemoryEdit> SceneMemoryEdits,
    IReadOnlyList<AiFixTimelineAction> TimelineActions,
    IReadOnlyList<AiFixVideoAction> VideoActions,
    IReadOnlyList<string> Warnings);
