using AgctorSDK.Core.Ollama;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace AgctorSDK.CodeGraph.Llm
{
    public sealed class OllamaLlmClient : ILlmClient
    {
        private readonly HttpClient _http;
        private readonly string? _baseUrl;

        public OllamaLlmClient(HttpClient httpClient, string? baseUrl = null)
        {
            _http = httpClient;
            _baseUrl = baseUrl ?? httpClient.BaseAddress?.AbsoluteUri;
        }

        public async Task<string> CompleteAsync(string prompt, LlmOptions? options = null)
        {
            var defaults = OllamaRuntimeConfiguration.GetDefaults();
            var url = (_baseUrl ?? defaults.Url).TrimEnd('/');
            options ??= new LlmOptions(defaults.Model);
            var request = new
            {
                model = options.Model,
                prompt,
                stream = false,
                options = new { temperature = options.Temperature, num_predict = options.MaxTokens }
            };
            using var resp = await _http.PostAsJsonAsync($"{url}/api/generate", request);
            resp.EnsureSuccessStatusCode();
            var payload = await resp.Content.ReadFromJsonAsync<OllamaResponse>();
            return payload?.response ?? string.Empty;
        }

        private record OllamaResponse(string response);
    }
} 