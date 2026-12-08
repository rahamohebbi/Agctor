namespace AgctorSDK.Host.Services;

/// <summary>
/// Persists operator overrides for <c>Agctor:LLM</c> into appsettings files (PRD-015).
/// </summary>
public interface ILlmUserSettingsService
{
    /// <summary>Writes <c>Agctor:LLM:DefaultModel</c> to appsettings.json and appsettings.User.json.</summary>
    Task PersistDefaultModelAsync(string model, CancellationToken cancellationToken = default);

    /// <summary>Writes non-null runtime <c>Agctor:LLM</c> keys (<c>OllamaApiUrl</c>, <c>DefaultModel</c>, <c>VisionModel</c>) without reboot.</summary>
    Task PersistRuntimeSettingsAsync(
        string? ollamaApiUrl,
        string? defaultModel,
        string? visionModel,
        CancellationToken cancellationToken = default) =>
        !string.IsNullOrWhiteSpace(defaultModel)
            ? PersistDefaultModelAsync(defaultModel, cancellationToken)
            : Task.CompletedTask;
}
