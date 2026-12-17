using AgctorSDK.Core.Workflows;

namespace AgctorSDK.Host.Services.Coding;

internal sealed record MemoryNode(string Id, string Kind, string Label, string Detail, string? Turn = null);
internal sealed record MemoryLink(string From, string To, string Relation);

// Project the normalized evidence retained with the conversation. A provider does not have to
// export its private index, support graph queries or even be online to inspect a past retrieval.
internal sealed class CodingMemoryGraph
{
    private readonly Dictionary<(string Kind, string Key), MemoryNode> _nodes = [];
    private readonly HashSet<MemoryLink> _links = [];
    private readonly List<(string Id, CodingState State)> _turns = [];

    private MemoryNode Add(string kind, string key, string label, string detail, string? turn = null)
    {
        if (_nodes.TryGetValue((kind, key), out var existing)) return existing;
        var node = new MemoryNode($"n{_nodes.Count}", kind, label.TakeText(150), detail.TakeText(300), turn);
        _nodes.Add((kind, key), node);
        return node;
    }

    public void Include(AgentRun run, CodingState state)
    {
        var turn = Add("chat", run.Id, state.Input.Goal, string.Join(" · ", state.Input.ProjectNames), run.Id);
        _turns.Add((run.Id, state));
        if (state.Context != null)
        {
            string PathOf(string path) => state.Input.Multi ? path : state.Input.Project + "/" + path;
            foreach (var group in state.Context.Hits.GroupBy(h => h.Path))
            {
                var path = PathOf(group.Key);
                var node = Add("source", path, Path.GetFileName(path), path);
                _links.Add(new(turn.Id, node.Id, "Lines " + string.Join(", ", group.Select(h => h.Line))));
            }
        }
        foreach (var item in state.Evidence)
        {
            var label = item.Source ?? "Memory excerpt";
            var key = state.Input.Project + "/" + item.Provider + "/" + (item.Source ?? run.Id + "/" + item.Text);
            var node = Add("memory", key, label, $"{state.Input.Project} · {item.Provider}");
            _links.Add(new(turn.Id, node.Id, "Retrieved"));
        }
        if (state.Visual is { } visual)
        {
            var node = Add("check", run.Id, "Visual QA · " + visual.Status, visual.Detail, run.Id);
            _links.Add(new(turn.Id, node.Id, "Visual check"));
        }
    }

    public object Build(string head)
    {
        foreach (var (id, state) in _turns)
        {
            var from = _nodes[("chat", id)];
            foreach (var recalled in state.Recall?.Turns ?? [])
                if (_nodes.TryGetValue(("chat", recalled.Id), out var to))
                    _links.Add(new(from.Id, to.Id, recalled.Reason == "relevant" ? "Relevant" : "Recent"));
            string PathOf(string path) => state.Input.Multi ? path : state.Input.Project + "/" + path;
            foreach (var hit in state.Context?.Hits ?? [])
                foreach (var related in hit.Related)
                    if (_nodes.TryGetValue(("source", PathOf(related)), out var to))
                    {
                        var file = _nodes[("source", PathOf(hit.Path))];
                        if (!_links.Contains(new(to.Id, file.Id, "Related file")))
                            _links.Add(new(file.Id, to.Id, "Related file"));
                    }
        }
        var index = _turns.Select(t => t.State.Context).FirstOrDefault(c => c != null);
        return new
        {
            focus = _nodes.GetValueOrDefault(("chat", head))?.Id,
            nodes = _nodes.Values, links = _links, lookback = CodingMemory.Lookback,
            snapshot = index == null ? null : new { index.Files, index.Vectors, index.Links, index.Limited, index.Ranking }
        };
    }
}
