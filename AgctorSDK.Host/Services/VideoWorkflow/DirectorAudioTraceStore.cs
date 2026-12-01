using System.Collections.Concurrent;
using System.Diagnostics;
using AgctorSDK.Core.Workflows;

namespace AgctorSDK.Host.Services.VideoWorkflow;

public sealed record DirectorAudioTraceSnapshot(
    string TraceId,
    string Status,
    string Phase,
    string Summary,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<AgentGraphNode> Nodes,
    IReadOnlyList<AgentGraphEdge> Edges,
    IReadOnlyList<AgentActiveCall> ActiveCalls,
    IReadOnlyList<AgentRunEvent> Events);

/// <summary>
/// Thread-safe, bounded live telemetry store for Director Audio orchestration so Cynelo's
/// Agentic Graph dialog can observe active agent handoffs, durations, and errors in real time.
/// </summary>
public sealed class DirectorAudioTraceStore
{
    public static readonly DirectorAudioTraceStore Shared = new();

    private const int MaxTraces = 32;
    private readonly ConcurrentDictionary<string, TraceEntry> _traces = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();

    private sealed class TraceEntry
    {
        public readonly object Gate = new();
        public required string TraceId;
        public string Status = "running";
        public string Phase = "plan";
        public string Summary = "Director is starting audio orchestration.";
        public DateTimeOffset UpdatedAt = DateTimeOffset.UtcNow;
        public long NextSeq;
        public readonly Dictionary<string, AgentActiveCall> ActiveCalls = new(StringComparer.Ordinal);
        public readonly List<AgentRunEvent> Events = [];
    }

    public string Begin(string traceId, string mode, int clipCount, string? storyName, string? directorNote)
    {
        var entry = _traces.GetOrAdd(traceId, id =>
        {
            _order.Enqueue(id);
            while (_traces.Count > MaxTraces && _order.TryDequeue(out var oldest))
                _traces.TryRemove(oldest, out _);
            return new TraceEntry { TraceId = id };
        });

        lock (entry.Gate)
        {
            entry.Status = "running";
            entry.Phase = "director";
            entry.Summary = $"Director curating {mode} audio across {clipCount} clip(s).";
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            AppendLocked(
                entry,
                agent: "Human",
                kind: "activity",
                message: string.IsNullOrWhiteSpace(directorNote)
                    ? $"Start Director Audio ({mode}) for {clipCount} clip(s) in '{storyName ?? "story"}'."
                    : $"Start Director Audio ({mode}) for {clipCount} clip(s). Note: {directorNote.Trim()}",
                route: new AgentMessageRoute(
                    From: "Human",
                    To: "Director",
                    Phase: "director",
                    ExchangeId: $"{traceId}-start",
                    FromKind: "human",
                    ToKind: "agent",
                    FromDetail: "You",
                    ToDetail: "Director",
                    Operation: "Start Director audio",
                    Outcome: "completed"));
        }

        return traceId;
    }

    public string StartCall(
        string traceId,
        string from,
        string to,
        string fromKind,
        string toKind,
        string phase,
        string operation,
        string message,
        string? fromDetail = null,
        string? toDetail = null)
    {
        var exchangeId = $"{traceId}-{Guid.NewGuid():N}"[..Math.Min(36, traceId.Length + 13)];
        if (!_traces.TryGetValue(traceId, out var entry)) return exchangeId;

        var now = DateTimeOffset.UtcNow;
        var route = new AgentMessageRoute(
            From: from,
            To: to,
            Phase: phase,
            ExchangeId: exchangeId,
            FromKind: fromKind,
            ToKind: toKind,
            FromDetail: fromDetail,
            ToDetail: toDetail,
            Operation: operation,
            Outcome: "started");

        lock (entry.Gate)
        {
            entry.Phase = phase;
            entry.Summary = $"{from} → {to}: {operation}";
            entry.UpdatedAt = now;
            entry.ActiveCalls[exchangeId] = new AgentActiveCall(
                exchangeId, from, to, operation, now, now.AddMinutes(3), fromKind, toKind);
            AppendLocked(entry, from, "activity", message, route);
        }

        return exchangeId;
    }

    public void CompleteCall(
        string traceId,
        string exchangeId,
        string from,
        string to,
        string fromKind,
        string toKind,
        string phase,
        string operation,
        string outcome,
        long? durationMs,
        string message,
        string? fromDetail = null,
        string? toDetail = null)
    {
        if (!_traces.TryGetValue(traceId, out var entry)) return;

        var now = DateTimeOffset.UtcNow;
        var route = new AgentMessageRoute(
            From: from,
            To: to,
            Phase: phase,
            ExchangeId: exchangeId,
            FromKind: fromKind,
            ToKind: toKind,
            FromDetail: fromDetail,
            ToDetail: toDetail,
            Operation: operation,
            Outcome: outcome,
            DurationMs: durationMs);

        lock (entry.Gate)
        {
            entry.UpdatedAt = now;
            entry.ActiveCalls.Remove(exchangeId);
            AppendLocked(entry, from, outcome == "failed" ? "error" : "activity", message, route);
        }
    }

    public void Complete(string traceId, string status, string summary)
    {
        if (!_traces.TryGetValue(traceId, out var entry)) return;

        lock (entry.Gate)
        {
            entry.Status = status;
            entry.Summary = summary;
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            entry.ActiveCalls.Clear();
            AppendLocked(
                entry,
                agent: "Director",
                kind: status == "failed" ? "error" : "completed",
                message: summary,
                route: new AgentMessageRoute(
                    From: "Director",
                    To: "Output",
                    Phase: "done",
                    ExchangeId: $"{traceId}-done",
                    FromKind: "agent",
                    ToKind: "output",
                    FromDetail: "Director",
                    ToDetail: "Curated cues",
                    Operation: status == "failed" ? "Director failed" : "Curate cues",
                    Outcome: status == "failed" ? "failed" : "completed"));
        }
    }

    public DirectorAudioTraceSnapshot? GetSnapshot(string traceId)
    {
        if (!_traces.TryGetValue(traceId, out var entry)) return null;

        lock (entry.Gate)
        {
            var nodes = new Dictionary<string, AgentGraphNode>(StringComparer.Ordinal)
            {
                ["Human"] = new("Human", "human", "You"),
                ["Director"] = new("Director", "agent", "Director"),
                ["Scene Memory"] = new("Scene Memory", "memory", "Story & timed events"),
                ["Visual critic"] = new("Visual critic", "agent", "Frame & action timing"),
                ["Dialogue supervisor"] = new("Dialogue supervisor", "agent", "Whisper + <d> sync"),
                ["Audio Engineer"] = new("Audio Engineer", "agent", "Cue & Foley curation"),
                ["Ollama"] = new("Ollama", "llm", "Local model"),
                ["Output"] = new("Output", "output", "Curated timeline cues"),
            };

            var edgeMap = new Dictionary<string, AgentGraphEdge>(StringComparer.Ordinal);
            void UpsertEdge(string from, string to, string? op, string? outcome, DateTimeOffset at)
            {
                var key = $"{from}\0{to}\0{op ?? ""}";
                if (edgeMap.TryGetValue(key, out var existing))
                    edgeMap[key] = existing with { Outcome = outcome ?? existing.Outcome, Count = existing.Count + 1, LastAt = at };
                else
                    edgeMap[key] = new AgentGraphEdge(from, to, op, outcome, 1, at);
            }

            foreach (var ev in entry.Events)
            {
                if (ev.Route is not { } r) continue;
                if (!nodes.ContainsKey(r.From))
                    nodes[r.From] = new AgentGraphNode(r.From, r.FromKind, r.FromDetail);
                if (!nodes.ContainsKey(r.To))
                    nodes[r.To] = new AgentGraphNode(r.To, r.ToKind, r.ToDetail);
                UpsertEdge(r.From, r.To, r.Operation, r.Outcome, ev.At);
            }

            return new DirectorAudioTraceSnapshot(
                entry.TraceId,
                entry.Status,
                entry.Phase,
                entry.Summary,
                entry.UpdatedAt,
                nodes.Values.ToArray(),
                edgeMap.Values.ToArray(),
                entry.ActiveCalls.Values.OrderBy(c => c.StartedAt).ToArray(),
                entry.Events.ToArray());
        }
    }

    public static long ElapsedMs(Stopwatch sw) => Math.Max(1, sw.ElapsedMilliseconds);

    private static void AppendLocked(TraceEntry entry, string agent, string kind, string message, AgentMessageRoute? route)
    {
        entry.NextSeq++;
        entry.Events.Add(new AgentRunEvent(
            Sequence: entry.NextSeq,
            RunId: entry.TraceId,
            At: DateTimeOffset.UtcNow,
            Agent: agent,
            Kind: kind,
            Message: message,
            Route: route));
        if (entry.Events.Count > 200)
            entry.Events.RemoveAt(0);
    }
}
