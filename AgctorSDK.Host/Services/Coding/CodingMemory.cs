using System.Text.Json;
using AgctorSDK.Core.Rag;
using AgctorSDK.Core.Retrieval;

namespace AgctorSDK.Host.Services.Coding;

public sealed record RecalledTurn(string Id, string Reason, int Tokens);
public sealed record ChatRecall(string Provider, int Eligible, RecalledTurn[] Turns);

/// <summary>Rank a bounded, already authorized branch of the chat. Only original turns can reach the prompt.</summary>
public sealed class CodingMemory(IRetrievalProvider<RagPassageQuery, RagQueryResult> provider)
{
    public const int Lookback = 30, Limit = 6, TokenBudget = 2400;
    internal static int Tokens(CodingTurn turn) =>
        CodingText.EstimateTokens(JsonSerializer.Serialize(turn, JsonSerializerOptions.Web));

    internal async Task RecallAsync(CodingState state, List<(string Id, CodingTurn Turn)> newestFirst, CancellationToken ct)
    {
        if (newestFirst.Count == 0) return;
        var selected = new Dictionary<string, string>();
        var source = "Recent turns";
        foreach (var row in newestFirst.Take(2)) selected.Add(row.Id, "recent");
        if (newestFirst.Count > Limit)
        {
            var passages = newestFirst.Skip(2).Select(row =>
                new RagContextChunk(row.Turn.User + "\n" + row.Turn.Assistant, SourcePath: row.Id)).ToArray();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                var result = await provider.QueryAsync(new(state.Input.Goal, passages, Limit - 2), timeout.Token)
                    .WaitAsync(timeout.Token);
                if (string.IsNullOrEmpty(result.Error))
                    foreach (var chunk in result.Chunks.Take(Limit - 2))
                        if (chunk.SourcePath is { } id && passages.Any(p => p.SourcePath == id) && selected.TryAdd(id, "relevant"))
                            source = provider.ProviderId;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                source = "Recent turns (retrieval unavailable)";
            }
        }
        ct.ThrowIfCancellationRequested();
        var byId = newestFirst.ToDictionary(r => r.Id, r => r.Turn);
        foreach (var row in newestFirst) selected.TryAdd(row.Id, "recent");
        int room = TokenBudget;
        var turns = new Dictionary<string, (CodingTurn Text, RecalledTurn Info)>();
        foreach (var (id, reason) in selected)
        {
            if (turns.Count >= Limit || room < 80) break;
            var turn = byId[id];
            // Reserve space for the other selected messages, including older relevant decisions.
            var allowance = room - 120 * (Math.Min(Limit, newestFirst.Count) - turns.Count - 1);
            while (Tokens(turn) + 1 > allowance)
                turn = turn.Assistant.Length > turn.User.Length
                    ? turn with { Assistant = turn.Assistant.TakeText(turn.Assistant.Length / 2) }
                    : turn with { User = turn.User.TakeText(turn.User.Length / 2) };
            var cost = Tokens(turn) + 1;
            room -= cost;
            turns.Add(id, (turn, new(id, reason, cost)));
        }
        var ordered = newestFirst.Where(r => turns.ContainsKey(r.Id)).Reverse().Select(r => turns[r.Id]).ToArray();
        state.History = ordered.Select(t => t.Text).ToArray();
        state.Recall = new(source, newestFirst.Count, ordered.Select(t => t.Info).ToArray());
    }
}
