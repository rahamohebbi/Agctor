using System.Net.Sockets;
using System.Text.Json;

namespace AgctorSDK.Host.Services.Stage3DWorkflow;

/// <summary>
/// Formats 3D-step exceptions for the Director card and activity log.
/// HttpRequestException used to collapse every compile/health failure into
/// "Cynelo3D or Ollama could not be reached", hiding the real 500 body.
/// </summary>
internal static class Stage3DStepFailure
{
    public const string UnreachableMarker = "Cynelo3D or Ollama could not be reached";
    public const string GenericMarker = "The current 3D step encountered an error";

    public static bool IsUnreachable(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is SocketException) return true;
            if (e is HttpRequestException http && http.StatusCode is null)
                return true;
            if (e is TaskCanceledException && e.InnerException is TimeoutException)
                return true;
        }
        return false;
    }

    public static string Flatten(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e != null && parts.Count < 4; e = e.InnerException)
        {
            var msg = (e.Message ?? "").Trim();
            if (msg.Length == 0) continue;
            var piece = $"{e.GetType().Name}: {msg}";
            if (parts.Count == 0 || !parts[^1].Contains(msg, StringComparison.Ordinal))
                parts.Add(piece);
        }
        return parts.Count == 0 ? ex.GetType().Name : string.Join(" → ", parts);
    }

    public static string DirectorPrompt(Exception ex, int failures, string? phase)
    {
        if (phase is "architect" or "blocking" or "cinematography" or "critic")
        {
            var reason = IsUnreachable(ex) ? $"Could not reach Ollama. {ex.Message}" : ex.Message;
            return $"3D {phase} failed (attempt {failures}). {reason}";
        }
        var headline = IsUnreachable(ex) ? UnreachableMarker : GenericMarker;
        var phaseBit = string.IsNullOrWhiteSpace(phase) ? "" : $" during {phase}";
        return $"{headline}{phaseBit} ({failures}/3): {Flatten(ex)}";
    }

    public static string HttpError(string url, int status, string? reason, string? body)
    {
        var extracted = ExtractJsonError(body);
        if (!string.IsNullOrWhiteSpace(extracted))
            return $"Cynelo3D {url} returned {status}: {extracted}";
        var excerpt = string.IsNullOrWhiteSpace(body) ? (reason ?? "no body") : Trim(body, 800);
        return $"Cynelo3D {url} returned {status} {reason}: {excerpt}";
    }

    public static string ExtractJsonError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "";
            foreach (var name in new[] { "error", "detail", "title", "message" })
            {
                if (root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
                {
                    var text = el.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) return text!;
                }
            }
        }
        catch (JsonException)
        {
            // Body was not JSON — caller falls back to a raw excerpt.
        }
        return "";
    }

    public static string MissingProperty(string url, string property, JsonElement body) =>
        $"Cynelo3D {url} response missing '{property}': {Trim(body.GetRawText(), 400)}";

    private static string Trim(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
