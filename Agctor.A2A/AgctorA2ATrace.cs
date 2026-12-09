using Microsoft.AspNetCore.Http;

namespace Agctor.A2A;

/// <summary>
/// Holds the inbound trace headers for the A2A request that is running on this async flow.
/// The JSON-RPC handler does not receive the HTTP request, so the endpoint filter stashes it here.
/// </summary>
internal static class AgctorA2ATrace
{
    private static readonly AsyncLocal<Scope?> Current = new();

    public static string? TraceId => BlankToNull(Current.Value?.TraceId);

    public static string? TraceParent => BlankToNull(Current.Value?.TraceParent);

    public static IDisposable Begin(HttpRequest request)
    {
        var previous = Current.Value;
        Current.Value = new Scope(
            request.Headers[AgctorA2AHeaders.TraceId].ToString(),
            request.Headers[AgctorA2AHeaders.TraceParent].ToString());
        return new Pop(previous);
    }

    private static string? BlankToNull(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;

    private sealed class Scope(string traceId, string traceParent)
    {
        public string TraceId { get; } = traceId;
        public string TraceParent { get; } = traceParent;
    }

    private sealed class Pop(Scope? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
