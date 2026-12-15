namespace AgctorSDK.Host.Services;

/// <summary>
/// Lists models installed and running in the configured Ollama instance (<c>/api/tags</c> and <c>/api/ps</c>).
/// </summary>
public interface IOllamaModelCatalog
{
    /// <summary>Returns local models, or throws if Ollama is unreachable or returns an error.</summary>
    Task<IReadOnlyList<OllamaModelListItem>> ListLocalModelsAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns models currently loaded in memory/VRAM (<c>/api/ps</c>), or empty when none are loaded.</summary>
    Task<IReadOnlyList<OllamaRunningModelItem>> ListRunningModelsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<OllamaRunningModelItem>>(Array.Empty<OllamaRunningModelItem>());
}

/// <summary>Subset of Ollama tag fields needed for the dashboard and settings UI.</summary>
public sealed class OllamaModelListItem
{
    public string Name { get; init; } = "";
    public string? Digest { get; init; }
    public long? Size { get; init; }
    public string? ModifiedAt { get; init; }
    public string? ParameterSize { get; init; }
    public string? QuantizationLevel { get; init; }
    public string? Family { get; init; }
    public IReadOnlyList<string>? Families { get; init; }
}

/// <summary>Model currently loaded in Ollama memory/VRAM (<c>GET /api/ps</c>).</summary>
public sealed class OllamaRunningModelItem
{
    public string Name { get; init; } = "";
    public long? Size { get; init; }
    public long? SizeVram { get; init; }
    public int? ContextLength { get; init; }
    public string? ExpiresAt { get; init; }
    public string? ParameterSize { get; init; }
    public string? QuantizationLevel { get; init; }
}
