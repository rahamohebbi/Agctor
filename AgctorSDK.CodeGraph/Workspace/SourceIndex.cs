using System.Text;
using System.Text.RegularExpressions;

namespace AgctorSDK.CodeGraph.Workspace;

public sealed record SourceHit(string Path, int Line, string Hash, string Excerpt, string[] Related);
public sealed record SourceContext(int Files, int Vectors, int Links, int Reused, bool Limited, SourceHit[] Hits, string? Ranking = null);

/// <summary>One hot workspace. Reuse content-addressed sparse vectors, rebuild links on every
/// refresh so deleted files and ambiguous symbol names never retain stale edges.</summary>
public sealed class SourceIndex
{
    private sealed record Chunk(int Start, int Length, int Line, Dictionary<int, int> Terms);
    private sealed record Document(string Hash, string[] Defines, string[] References, List<Chunk> Chunks);
    private Dictionary<string, Document> _cache = new();
    private string? _root;
    private readonly SemaphoreSlim _gate = new(1);
    private static readonly Regex Word = new(@"[a-zA-Z][a-zA-Z0-9_]{1,79}", RegexOptions.Compiled);
    private static readonly Regex Parts = new(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+", RegexOptions.Compiled);
    private static readonly Regex Declaration = new(@"\b(?:class|record|interface|struct|enum|def|function|func|type|trait)\s+(\w+)", RegexOptions.Compiled);
    private static readonly Regex Import = new("""\b(?:from|import|require|use)\s*\(?\s*["']?(?:[./\w-]+/)?([\w-]+)""", RegexOptions.Compiled);
    private static readonly Regex Asset = new("""\b(?:src|href)\s*=\s*["'](?:[~./\w-]+/)?([\w.-]+\.(?:js|mjs|css))(?:[?#"'])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
        { "the", "and", "this", "for", "new", "var", "public", "private", "return", "string", "void", "from", "using", "with", "const", "class" };

    private static Dictionary<int, int> Vector(string text)
    {
        var terms = new Dictionary<int, int>();
        foreach (Match match in Word.Matches(text))
        {
            Add(match.Value);
            foreach (Match part in Parts.Matches(match.Value))
                if (part.Length != match.Length) Add(part.Value);
        }
        return terms;

        void Add(string term)
        {
            if (term.Length < 2 || Common.Contains(term)) return;
            int id = StringComparer.OrdinalIgnoreCase.GetHashCode(term);
            terms[id] = terms.GetValueOrDefault(id) + 1;
        }
    }

    private static Document Analyze(string path, string hash, string text)
    {
        var chunks = new List<Chunk>();
        int line = 1;
        for (int start = 0; start < text.Length;)
        {
            int end = Math.Min(text.Length, start + 1800);
            if (end < text.Length)
            {
                int boundary = text.LastIndexOf('\n', end - 1, 650);
                if (boundary >= 0) end = boundary + 1;
                if (char.IsLowSurrogate(text[end])) end--;
            }
            var excerpt = text[start..end];
            chunks.Add(new(start, end - start, line, Vector(path + "\n" + excerpt)));
            line += excerpt.Count(c => c == '\n');
            start = end;
        }
        var names = Declaration.Matches(text).Select(m => m.Groups[1].Value)
            .Prepend("file:" + Path.GetFileNameWithoutExtension(path)).Prepend("asset:" + Path.GetFileName(path))
            .Distinct().Take(128).ToArray();
        var assets = Path.GetExtension(path) is ".html" or ".cshtml" or ".razor" or ".vue" or ".svelte"
            ? Asset.Matches(text).Take(128).Select(m => "asset:" + m.Groups[1].Value) : [];
        var refs = Word.Matches(text).Select(m => m.Value).Where(t => t.Length > 2 && !Common.Contains(t))
            .Take(8192).Distinct().Take(1024)
            .Concat(Import.Matches(text).Take(128).Select(m => "file:" + m.Groups[1].Value)).Concat(assets).ToArray();
        return new(hash, names, refs, chunks);
    }

    public async Task<SourceContext> SearchAsync(string root, string query, CancellationToken ct, int maxHits = 6)
        => await SearchAsync(root, query, ct, maxHits, false);

    public async Task<SourceContext> SearchAsync(string root, string query, CancellationToken ct, int maxHits, bool preferUi)
    {
        await _gate.WaitAsync(ct);
        try { return Search(root, query, ct, Math.Clamp(maxHits, 1, 24), preferUi); }
        finally { _gate.Release(); }
    }

    /// <summary>All allowed chunks for graph retrieval, within the same file and character limits as search.</summary>
    public async Task<SourceContext> SnapshotAsync(string root, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return Search(root, "", ct, 0); }
        finally { _gate.Release(); }
    }

    private SourceContext Search(string root, string query, CancellationToken ct, int maxHits, bool preferUi = false)
    {
        var snapshot = maxHits == 0 ? new Dictionary<string, string>() : null;
        var docs = new Dictionary<string, Document>();
        int reused = 0, length = 0, count = 0;
        bool limited = false;
        foreach (var path in SourceFiles.Enumerate(root, ct))
        {
            string text;
            try { text = SourceFiles.Read(SourceFiles.Resolve(root, path)); }
            catch (Exception ex) when (ex is DecoderFallbackException or InvalidDataException) { continue; }
            length += text.Length;
            if (length > 24_000_000 || docs.Count >= 8000) { limited = true; break; }
            if (snapshot != null) snapshot[path] = text;
            var hash = SourceFiles.Hash(text);
            if (root == _root && _cache.TryGetValue(path, out var old) && old.Hash == hash)
            {
                docs[path] = old;
                reused++;
            }
            else docs[path] = Analyze(path, hash, text);
            count += docs[path].Chunks.Count;
        }
        _root = root;
        _cache = docs;

        // Only unique declarations/file stems can be inferred as targets. No quadratic file joins.
        var symbols = new Dictionary<string, string?>();
        foreach (var (path, doc) in docs)
            foreach (var name in doc.Defines)
                if (!symbols.TryAdd(name, path)) symbols[name] = null;
        var links = docs.Keys.ToDictionary(p => p, _ => new HashSet<string>());
        foreach (var (path, doc) in docs)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var name in doc.References)
                if (symbols.GetValueOrDefault(name) is string target && target != path)
                {
                    links[path].Add(target);
                    links[target].Add(path);
                }
        }

        if (snapshot != null)
        {
            var all = new List<SourceHit>(count);
            foreach (var (path, doc) in docs)
            {
                ct.ThrowIfCancellationRequested();
                var related = links[path].Order(StringComparer.Ordinal).Take(32).ToArray();
                foreach (var chunk in doc.Chunks)
                    all.Add(new(path, chunk.Line, doc.Hash, snapshot[path].Substring(chunk.Start, chunk.Length), related));
            }
            return new(docs.Count, count, links.Values.Sum(s => s.Count) / 2, reused, limited, all.ToArray());
        }

        var terms = Vector(query).Keys.Take(80).ToArray();
        var frequencies = terms.ToDictionary(t => t, _ => 0);
        foreach (var doc in docs.Values)
            foreach (var chunk in doc.Chunks)
                foreach (var term in terms)
                    if (chunk.Terms.ContainsKey(term)) frequencies[term]++;
        var weights = frequencies.ToDictionary(k => k.Key, k => Math.Log(1 + (count + 1.0) / (1 + k.Value)));
        var ranked = new List<(string Path, Chunk Chunk, double Score)>();
        foreach (var (path, doc) in docs)
        {
            ct.ThrowIfCancellationRequested();
            var filename = Path.GetFileName(path);
            var boost = query.Contains(filename, StringComparison.OrdinalIgnoreCase) ? 20 :
                filename is "AGENTS.md" or "README.md" or "package.json" || filename.EndsWith(".csproj") ? 0.2 : 0;
            foreach (var chunk in doc.Chunks)
            {
                double score = boost;
                foreach (var term in terms)
                    if (chunk.Terms.TryGetValue(term, out int tf))
                        score += weights[term] * (2.2 * tf / (tf + 1.2));
                if (preferUi && score > 0)
                {
                    if (Path.GetExtension(path) is ".js" or ".ts" or ".mjs" or ".tsx" or ".jsx" or ".vue" or ".svelte"
                        or ".cshtml" or ".html" or ".razor" or ".css" or ".scss")
                        score *= links[path].Count > 0 ? 1.65 : 1.35;
                    else if (path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) score *= .25;
                }
                ranked.Add((path, chunk, score));
            }
        }
        var seeds = ranked.OrderByDescending(x => x.Score).DistinctBy(x => x.Path).Take(3).ToArray();
        var near = seeds.Where(x => x.Score > 0).SelectMany(x => links[x.Path]).ToHashSet();
        var hits = new List<SourceHit>();
        foreach (var (path, chunk, _) in ranked.OrderByDescending(x => x.Score + (near.Contains(x.Path) ? 1 : 0)))
        {
            if (hits.Count == maxHits) break;
            if (hits.Count(h => h.Path == path) >= 2) continue;
            var text = SourceFiles.Read(SourceFiles.Resolve(root, path));
            if (SourceFiles.Hash(text) != docs[path].Hash) throw new IOException("Source changed during indexing. Retry.");
            hits.Add(new(path, chunk.Line, docs[path].Hash, text.Substring(chunk.Start, chunk.Length),
                links[path].Order(StringComparer.Ordinal).Take(5).ToArray()));
        }
        return new(docs.Count, count, links.Values.Sum(s => s.Count) / 2, reused, limited, hits.ToArray());
    }
}
