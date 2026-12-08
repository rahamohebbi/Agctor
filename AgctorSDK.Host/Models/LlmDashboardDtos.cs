namespace AgctorSDK.Host.Models;

/// <summary>Request body for <c>PUT /api/Llm/default-model</c> (PRD-015).</summary>
public sealed class LlmDefaultModelRequest
{
    /// <summary>Ollama model id (e.g. <c>llama3:latest</c>).</summary>
    public string Model { get; set; } = "";
}

/// <summary>Wrapped list for JSON consistency with other Host APIs.</summary>
public sealed class LlmModelsResponse
{
    public IReadOnlyList<LlmModelItemDto> Models { get; init; } = Array.Empty<LlmModelItemDto>();
}

public sealed class LlmModelItemDto
{
    public string Name { get; init; } = "";
    public long? Size { get; init; }
    public string? ModifiedAt { get; init; }
    public string? ParameterSize { get; init; }
    public string? QuantizationLevel { get; init; }
    public string? Family { get; init; }
    public IReadOnlyList<string>? Families { get; init; }
}

public sealed class LlmRunningModelDto
{
    public string Name { get; init; } = "";
    public long? Size { get; init; }
    public long? SizeVram { get; init; }
    public int? ContextLength { get; init; }
    public string? ExpiresAt { get; init; }
    public string? ParameterSize { get; init; }
    public string? QuantizationLevel { get; init; }
}

/// <summary>Result of applying a new default; optional warning when catalog verify is suspicious.</summary>
public sealed class SetLlmDefaultModelResponse
{
    public string? Warning { get; init; }
}

/// <summary>Request body for <c>PUT /api/Llm/runtime</c> to hot-swap Ollama server URL and/or models without reboot.</summary>
public sealed class UpdateLlmRuntimeRequest
{
    public string? OllamaApiUrl { get; set; }
    public string? DefaultModel { get; set; }
    public string? VisionModel { get; set; }
    /// <summary>When true and AGCTOR is already configured to proxy through Cynelo's <c>/ollama</c> bridge, preserves the bridge URL.</summary>
    public bool PreserveBridgeUrl { get; set; } = true;
}

public sealed class LlmRuntimeStatusResponse
{
    public string OllamaApiUrl { get; init; } = "";
    public string DefaultModel { get; init; } = "";
    public string VisionModel { get; init; } = "";
    public bool Reachable { get; init; }
    public string? Warning { get; init; }
    public IReadOnlyList<LlmRunningModelDto> RunningModels { get; init; } = Array.Empty<LlmRunningModelDto>();
    public IReadOnlyList<LlmModelItemDto> InstalledModels { get; init; } = Array.Empty<LlmModelItemDto>();
}
