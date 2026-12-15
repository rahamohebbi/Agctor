using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using AgctorSDK.Core.Agents;

namespace AgctorSDK.Host.Services;

/// <summary>
/// Calls Ollama <c>GET /api/tags</c> and <c>GET /api/ps</c> using the same base URL as <see cref="LLMAgent"/> runtime defaults.
/// </summary>
public sealed class OllamaModelCatalog : IOllamaModelCatalog
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public async Task<IReadOnlyList<OllamaModelListItem>> ListLocalModelsAsync(CancellationToken cancellationToken = default)
    {
        var baseUrl = LLMAgent.GetConfiguredOllamaApiUrl().TrimEnd('/');
        return await ReadTagsAsync(Http, baseUrl, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<OllamaModelListItem>> ReadTagsAsync(HttpClient http, string baseUrl, CancellationToken cancellationToken)
    {
        using var resp = await http.GetAsync($"{baseUrl}/api/tags", cancellationToken).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        var payload = await resp.Content.ReadFromJsonAsync<OllamaTagsResponse>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (payload?.Models == null)
            return Array.Empty<OllamaModelListItem>();

        return payload.Models
            .Where(m => !string.IsNullOrWhiteSpace(m.Name))
            .Select(m => new OllamaModelListItem
            {
                Name = m.Name!.Trim(),
                Digest = m.Digest,
                Size = m.Size,
                ModifiedAt = m.ModifiedAt,
                ParameterSize = m.Details?.ParameterSize,
                QuantizationLevel = m.Details?.QuantizationLevel,
                Family = m.Details?.Family,
                Families = m.Details?.Families
            })
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<OllamaRunningModelItem>> ListRunningModelsAsync(CancellationToken cancellationToken = default)
    {
        var baseUrl = LLMAgent.GetConfiguredOllamaApiUrl().TrimEnd('/');
        using var resp = await Http.GetAsync($"{baseUrl}/api/ps", cancellationToken).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return Array.Empty<OllamaRunningModelItem>();
        resp.EnsureSuccessStatusCode();
        var payload = await resp.Content.ReadFromJsonAsync<OllamaPsResponse>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (payload?.Models == null)
            return Array.Empty<OllamaRunningModelItem>();

        return payload.Models
            .Select(m => (Name: !string.IsNullOrWhiteSpace(m.Name) ? m.Name!.Trim() : m.Model?.Trim(), Raw: m))
            .Where(x => !string.IsNullOrWhiteSpace(x.Name))
            .Select(x => new OllamaRunningModelItem
            {
                Name = x.Name!,
                Size = x.Raw.Size,
                SizeVram = x.Raw.SizeVram,
                ContextLength = x.Raw.ContextLength,
                ExpiresAt = x.Raw.ExpiresAt,
                ParameterSize = x.Raw.Details?.ParameterSize,
                QuantizationLevel = x.Raw.Details?.QuantizationLevel
            })
            .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private sealed class OllamaTagsResponse
    {
        [JsonPropertyName("models")]
        public List<OllamaTagModel>? Models { get; set; }
    }

    private sealed class OllamaPsResponse
    {
        [JsonPropertyName("models")]
        public List<OllamaPsModel>? Models { get; set; }
    }

    private sealed class OllamaTagModel
    {
        [JsonPropertyName("digest")]
        public string? Digest { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("size")]
        public long? Size { get; set; }

        [JsonPropertyName("modified_at")]
        public string? ModifiedAt { get; set; }

        [JsonPropertyName("details")]
        public OllamaModelDetails? Details { get; set; }
    }

    private sealed class OllamaPsModel
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("model")]
        public string? Model { get; set; }

        [JsonPropertyName("size")]
        public long? Size { get; set; }

        [JsonPropertyName("size_vram")]
        public long? SizeVram { get; set; }

        [JsonPropertyName("context_length")]
        public int? ContextLength { get; set; }

        [JsonPropertyName("expires_at")]
        public string? ExpiresAt { get; set; }

        [JsonPropertyName("details")]
        public OllamaModelDetails? Details { get; set; }
    }

    private sealed class OllamaModelDetails
    {
        [JsonPropertyName("family")]
        public string? Family { get; set; }

        [JsonPropertyName("families")]
        public List<string>? Families { get; set; }

        [JsonPropertyName("parameter_size")]
        public string? ParameterSize { get; set; }

        [JsonPropertyName("quantization_level")]
        public string? QuantizationLevel { get; set; }
    }
}
