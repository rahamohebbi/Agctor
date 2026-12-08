using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AgctorSDK.Host.Services.Stage3DWorkflow;

public sealed class HttpCynelo3DClient(
    IHttpClientFactory clients,
    IOptionsMonitor<Stage3DOptions> options) : ICynelo3DClient
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private string ResolveBaseUrl(string? overrideUrl)
    {
        var raw = !string.IsNullOrWhiteSpace(overrideUrl)
            ? overrideUrl!.Trim()
            : options.CurrentValue.Cynelo3DUrl?.Trim() ?? "http://127.0.0.1:5090";
        return raw.TrimEnd('/');
    }

    public async Task<JsonElement?> GetStageAsync(string stageId, string? baseUrlOverride, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(stageId)) return null;
        var baseUrl = ResolveBaseUrl(baseUrlOverride);
        using var http = clients.CreateClient("Cynelo3DStage");
        using var res = await http.GetAsync($"{baseUrl}/api/stages/{Uri.EscapeDataString(stageId)}", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadFromJsonAsync<JsonElement>(WebJson, ct);
    }

    public async Task<Cynelo3DCompileOutcome> CompileAsync(
        string? existingStageId,
        JsonElement document,
        object? sceneMemorySeed,
        IReadOnlyList<Stage3DReferenceImage>? referenceImages,
        string summaryNote,
        string progressLabel,
        string? baseUrlOverride,
        CancellationToken ct)
    {
        var baseUrl = ResolveBaseUrl(baseUrlOverride);
        var url = string.IsNullOrWhiteSpace(existingStageId)
            ? $"{baseUrl}/api/stages/compile"
            : $"{baseUrl}/api/stages/{Uri.EscapeDataString(existingStageId)}/compile";

        var refs = referenceImages?.Where(r => !string.IsNullOrWhiteSpace(r.Base64Data))
            .Select(r => new
            {
                name = r.Name,
                role = string.IsNullOrWhiteSpace(r.Role) ? "Layout" : r.Role,
                mimeType = string.IsNullOrWhiteSpace(r.MimeType) ? "image/jpeg" : r.MimeType,
                dataUrl = r.Base64Data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    ? r.Base64Data
                    : $"data:{(string.IsNullOrWhiteSpace(r.MimeType) ? "image/jpeg" : r.MimeType)};base64,{r.Base64Data}"
            })
            .ToArray();

        var payload = new
        {
            document,
            sceneMemorySeed,
            referenceImages = refs,
            summaryNote,
            progressLabel,
            engineUsed = "agctor:scene-stage-3d"
        };

        using var http = clients.CreateClient("Cynelo3DStage");
        using var res = await http.PostAsJsonAsync(url, payload, WebJson, ct);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<JsonElement>(WebJson, ct);

        var id = body.GetProperty("id").GetString()!;
        var rev = body.GetProperty("revision").GetInt32();
        var glbUrl = body.TryGetProperty("glbUrl", out var g) && g.ValueKind == JsonValueKind.String
            ? g.GetString() ?? $"/api/stages/{id}/model.glb?rev={rev}"
            : $"/api/stages/{id}/model.glb?rev={rev}";
        var docOut = body.GetProperty("document");
        var timelineOut = body.GetProperty("timeline");
        var diagnosticsOut = body.TryGetProperty("diagnostics", out var d) ? d : default;

        return new Cynelo3DCompileOutcome(id, rev, glbUrl, docOut.Clone(), timelineOut.Clone(), diagnosticsOut.Clone());
    }

    public async Task<Cynelo3DDiagnosticBundle> GetDiagnosticsAsync(
        string stageId,
        bool includeSnapshots,
        string? baseUrlOverride,
        CancellationToken ct)
    {
        var baseUrl = ResolveBaseUrl(baseUrlOverride);
        var query = includeSnapshots ? "?includeSnapshots=true" : "";
        using var http = clients.CreateClient("Cynelo3DStage");
        using var res = await http.GetAsync($"{baseUrl}/api/stages/{Uri.EscapeDataString(stageId)}/diagnostics{query}", ct);
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<JsonElement>(WebJson, ct);

        var revision = body.TryGetProperty("revision", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt32() : 1;
        var diag = body.TryGetProperty("diagnostics", out var d) ? d.Clone() : default;
        var frames = new List<Cynelo3DDiagnosticFrame>();
        if (body.TryGetProperty("visualFrames", out var vf) && vf.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in vf.EnumerateArray())
            {
                var b64 = item.TryGetProperty("base64", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
                if (string.IsNullOrWhiteSpace(b64)) continue;
                frames.Add(new Cynelo3DDiagnosticFrame(
                    item.TryGetProperty("timeSec", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetDouble() : 0,
                    item.TryGetProperty("pass", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "clay" : "clay",
                    item.TryGetProperty("cameraDescription", out var cd) && cd.ValueKind == JsonValueKind.String ? cd.GetString() ?? "" : "",
                    b64!));
            }
        }

        return new Cynelo3DDiagnosticBundle(stageId, revision, diag, frames);
    }
}
