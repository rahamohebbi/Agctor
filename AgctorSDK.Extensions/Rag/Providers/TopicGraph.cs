using System.Numerics;
using System.Text.RegularExpressions;
using AgctorSDK.CodeGraph.Workspace;

namespace AgctorSDK.Extensions.Rag.Providers;

// A query-local bipartite graph. Chunks link to distinctive shared terms, semantic clusters and
// source files. Propagating through hubs avoids constructing an all-pairs similarity matrix.
internal static class TopicGraph
{
    private static readonly Regex Tokens = new(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|[\p{L}\d]+", RegexOptions.Compiled);
    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "from", "with", "this", "are", "what", "how", "can", "that", "using",
        "class", "public", "private", "static", "return", "new", "string", "var", "void", "async", "null"
    };
    private static IEnumerable<string> Terms(string text) => Tokens.Matches(text).Select(m => m.Value.ToLowerInvariant())
        .Where(t => t.Length is >= 2 and <= 80 && !Stop.Contains(t));

    private sealed class Node(SourceHit hit)
    {
        public SourceHit Hit => hit;
        public Dictionary<string, int> Words { get; } = Terms(hit.Path + " " + hit.Excerpt).GroupBy(t => t)
            .ToDictionary(g => g.Key, g => g.Count());
        public List<string> Hubs { get; } = [];
        public double Score;
        public double Support;
    }

    public static (SourceHit Hit, double Score)[] Select(SourceHit[] hits, string query, int limit,
        float[][]? vectors, bool graph, CancellationToken ct)
    {
        var queryTerms = Terms(query).Distinct().Take(80).ToArray();
        var nodes = new List<Node>(hits.Length);
        var frequency = new Dictionary<string, int>();
        foreach (var hit in hits)
        {
            ct.ThrowIfCancellationRequested();
            var node = new Node(hit);
            nodes.Add(node);
            foreach (var term in node.Words.Keys) frequency[term] = frequency.GetValueOrDefault(term) + 1;
        }
        double Weight(string term, int count) => Math.Log(1 + (double)hits.Length / frequency[term]) * count / (count + 1.2);
        var clusters = new List<float[]>();
        var fileScores = new Dictionary<string, double>();
        var hubs = new Dictionary<string, (double Best, int Count)>();
        for (int i = 0; i < nodes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var n = nodes[i];
            var path = n.Hit.Path;
            double lexical = queryTerms.Sum(t => n.Words.TryGetValue(t, out var tf) ? Weight(t, tf) : 0);
            n.Score = lexical / (lexical + 3);
            if (query.Contains(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)) n.Score += 1;
            if (vectors != null)
            {
                n.Score = .55 * n.Score + .75 * Math.Max(0, TensorDot(vectors[0], vectors[i + 1]));
                if (graph) n.Hubs.Add("#" + Cluster(clusters, vectors[i + 1]));
            }
            if (!graph) continue;
            n.Hubs.AddRange(n.Words.Where(p => frequency[p.Key] > 1 && frequency[p.Key] <= Math.Max(2, hits.Length / 3))
                .OrderByDescending(p => Weight(p.Key, p.Value)).Take(4).Select(p => p.Key));
            foreach (var key in n.Hubs)
            {
                var hub = hubs.GetValueOrDefault(key);
                hubs[key] = (Math.Max(hub.Best, n.Score), hub.Count + 1);
            }
            fileScores[path] = Math.Max(fileScores.GetValueOrDefault(path), n.Score);
        }
        if (graph)
            foreach (var n in nodes)
            {
                double topic = n.Hubs.Where(h => hubs[h].Count > 1).Select(h => hubs[h].Best).DefaultIfEmpty().Max();
                double neighbor = n.Hit.Related.Select(r => fileScores.GetValueOrDefault(r)).DefaultIfEmpty().Max();
                n.Support = Math.Max(.28 * topic, .45 * neighbor);
            }

        var selected = new List<(SourceHit, double)>();
        var seen = new HashSet<string>();
        var files = new Dictionary<string, int>();
        while (selected.Count < limit)
        {
            ct.ThrowIfCancellationRequested();
            Node? best = null;
            double score = 0;
            foreach (var n in nodes)
            {
                var taken = files.GetValueOrDefault(n.Hit.Path);
                if (graph && taken >= 2) continue;
                var repeated = n.Hubs.Count(seen.Contains);
                double value = (n.Score + n.Support) / (1 + .35 * repeated + (graph ? .65 * taken : 0));
                if (value > score) (best, score) = (n, value);
            }
            if (best == null) break;
            selected.Add((best.Hit, score));
            seen.UnionWith(best.Hubs);
            files[best.Hit.Path] = files.GetValueOrDefault(best.Hit.Path) + 1;
            nodes.Remove(best);
        }
        return selected.ToArray();
    }

    // Unit vectors and a bounded set of exemplars keep work linear in the number of chunks.
    private static int Cluster(List<float[]> centers, float[] vector)
    {
        float closest = float.NegativeInfinity;
        int index = 0;
        for (int i = 0; i < centers.Count; i++)
        {
            var similarity = TensorDot(centers[i], vector);
            if (similarity > closest) (closest, index) = (similarity, i);
        }
        if (closest >= .72f || centers.Count >= 32) return index;
        centers.Add(vector);
        return centers.Count - 1;
    }

    internal static float TensorDot(float[] a, float[] b)
    {
        float sum = 0;
        int i = 0;
        for (; i <= a.Length - Vector<float>.Count; i += Vector<float>.Count)
            sum += Vector.Dot(new Vector<float>(a, i), new Vector<float>(b, i));
        for (; i < a.Length; i++) sum += a[i] * b[i];
        return sum;
    }
}
