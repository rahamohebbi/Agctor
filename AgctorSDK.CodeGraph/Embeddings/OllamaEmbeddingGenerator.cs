using AgctorSDK.Core.Ollama;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace AgctorSDK.CodeGraph.Embeddings
{
    /// <summary>
    /// Embedding generator that hits a local Ollama instance using the nomic-embed-text model (default).
    /// Uses the current Ollama host unless the caller supplies an explicit base address.
    /// Configurable via constructor parameters so callers can swap model or host.
    /// </summary>
    public sealed class OllamaEmbeddingGenerator : IEmbeddingGenerator
    {
        private readonly HttpClient _http;
        private readonly string _model;

        public OllamaEmbeddingGenerator(HttpClient httpClient, string model = "nomic-embed-text")
        {
            _http = httpClient;
            _model = model;
        }

        private record OllamaRequest(string model, string prompt);
        private record OllamaResponse(float[] embedding);

        public async Task<float[]> GenerateEmbeddingAsync(string text)
        {
            var request = new { model = _model, prompt = text, stream = false };
            var url = (_http.BaseAddress?.AbsoluteUri ?? OllamaRuntimeConfiguration.GetOllamaApiUrl()).TrimEnd('/');
            using var resp = await _http.PostAsJsonAsync($"{url}/api/embeddings", request);
            resp.EnsureSuccessStatusCode();
            var payload = await resp.Content.ReadFromJsonAsync<OllamaResponse>();
            return payload?.embedding ?? []; // C# 12 array literal
        }
    }
} 