using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgctorSDK.Host.Services;

/// <summary>
/// Persists the Ollama default model into <c>appsettings.json</c> and <c>appsettings.User.json</c>
/// so the dashboard choice matches the files operators edit (PRD-015).
/// </summary>
public sealed class LlmUserSettingsService : ILlmUserSettingsService
{
    private readonly IHostEnvironment _environment;
    private readonly ILogger<LlmUserSettingsService> _logger;

    private static readonly JsonSerializerOptions JsonWriteOptions = new() { WriteIndented = true };

    public LlmUserSettingsService(IHostEnvironment environment, ILogger<LlmUserSettingsService> logger)
    {
        _environment = environment;
        _logger = logger;
    }

    private string UserSettingsPath => Path.Combine(_environment.ContentRootPath, "appsettings.User.json");
    private string AppSettingsPath => Path.Combine(_environment.ContentRootPath, "appsettings.json");

    public async Task PersistDefaultModelAsync(string model, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        await PersistRuntimeSettingsAsync(ollamaApiUrl: null, defaultModel: model.Trim(), visionModel: null, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task PersistRuntimeSettingsAsync(
        string? ollamaApiUrl,
        string? defaultModel,
        string? visionModel,
        CancellationToken cancellationToken = default)
    {
        var url = string.IsNullOrWhiteSpace(ollamaApiUrl) ? null : ollamaApiUrl.Trim().TrimEnd('/');
        var model = string.IsNullOrWhiteSpace(defaultModel) ? null : defaultModel.Trim();
        var vision = string.IsNullOrWhiteSpace(visionModel) ? null : visionModel.Trim();
        if (url == null && model == null && vision == null)
            return;

        // Base file: what most people open in the IDE.
        await MergeSettingsIntoFileAsync(AppSettingsPath, url, model, vision, createIfMissing: false, cancellationToken)
            .ConfigureAwait(false);

        // User overlay: keeps PRD-010 layering for other Agctor keys in the same file.
        await MergeSettingsIntoFileAsync(UserSettingsPath, url, model, vision, createIfMissing: true, cancellationToken)
            .ConfigureAwait(false);

        _logger.LogInformation(
            "Updated Agctor:LLM runtime settings (url={OllamaApiUrl}, defaultModel={Model}, visionModel={VisionModel})",
            url ?? "(unchanged)",
            model ?? "(unchanged)",
            vision ?? "(unchanged)");
    }

    /// <summary>Merge non-null <c>Agctor:LLM</c> fields without touching unrelated keys.</summary>
    private static async Task MergeSettingsIntoFileAsync(
        string path,
        string? ollamaApiUrl,
        string? model,
        string? visionModel,
        bool createIfMissing,
        CancellationToken cancellationToken)
    {
        JsonObject root;
        if (File.Exists(path))
        {
            var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            root = JsonNode.Parse(text)?.AsObject() ?? new JsonObject();
        }
        else if (createIfMissing)
        {
            root = new JsonObject();
        }
        else
        {
            return;
        }

        var agctor = root["Agctor"]?.AsObject() ?? new JsonObject();
        root["Agctor"] = agctor;

        var llm = agctor["LLM"]?.AsObject() ?? new JsonObject();
        agctor["LLM"] = llm;
        if (ollamaApiUrl != null)
            llm["OllamaApiUrl"] = ollamaApiUrl;
        if (model != null)
            llm["DefaultModel"] = model;
        if (visionModel != null)
            llm["VisionModel"] = visionModel;

        var json = root.ToJsonString(JsonWriteOptions);
        await File.WriteAllTextAsync(path, json, cancellationToken).ConfigureAwait(false);
    }
}
