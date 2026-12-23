using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace AgctorSDK.CodeGraph.Workspace;

public sealed record SourceMap(string[] Paths, int[] Chunks, int[][] Neighbors, int Reused, bool Limited, bool Persisted)
{
    // All three arrays use the same file IDs as Paths. References preserves edge direction.
    public int[][] References { get; init; } = [];
    public string[][] Symbols { get; init; } = [];
}
public sealed record SourceHit(string Path, int Line, string Hash, string Excerpt, string[] Related);
public sealed record SourceContext(int Files, int Vectors, int Links, int Reused, bool Limited, SourceHit[] Hits, string? Ranking = null);

/// <summary>Share a bounded cache across attached projects. Validate contents on every
/// scan and rebuild links from the current set of files, including after deletions.</summary>
public sealed partial class SourceIndex
{
    private sealed record Chunk(int Start, int Length, int Line, Dictionary<int, int> Terms);
    private sealed record Document(string Hash, string[] Defines, string[] Members, string[] References, List<Chunk> Chunks);
    private const int MaxFiles = 8000, MaxCharacters = 24_000_000;
    private sealed record Workspace(string Root, int Characters, Dictionary<string, Document> Documents);
    // Ordered most recently used first. No source text or user queries are retained.
    private readonly List<Workspace> _recent = new();

    private void Remember(Workspace workspace)
    {
        _recent.RemoveAll(item => item.Root == workspace.Root);
        _recent.Insert(0, workspace);
        while (_recent.Count > 8 || _recent.Sum(w => w.Characters) > MaxCharacters ||
               _recent.Sum(w => w.Documents.Count) > MaxFiles)
            _recent.RemoveAt(_recent.Count - 1);
    }

    private readonly SemaphoreSlim _gate = new(1);
    private static readonly Regex Word = new(@"[a-zA-Z][a-zA-Z0-9_]{1,79}", RegexOptions.Compiled);
    private static readonly Regex Parts = new(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+|\d+", RegexOptions.Compiled);
    private static readonly Regex Declaration = new(@"\b(?:class|record|interface|struct|enum|def|function|func|type|trait)\s+(\w+)", RegexOptions.Compiled);
    private static readonly Regex Import = new("""\b(?:from|import|require|use)\s*\(?\s*["']?(?:[./\w-]+/)?([\w-]+)""", RegexOptions.Compiled);
    private static readonly Regex ProjectReference = new("""<ProjectReference\s+[^>]*?Include\s*=\s*["'](?:[^"']*[/\\])?([^"'\\/]+\.\w+proj)["']""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Asset = new("""\b(?:src|href)\s*=\s*["'](?:[~./\w-]+/)?([\w.-]+\.(?:js|mjs|css))(?:[?#"'])""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly HashSet<string> Common = new(StringComparer.OrdinalIgnoreCase)
        { "the", "and", "this", "for", "new", "var", "public", "private", "return", "string", "void", "from", "using", "with", "const", "class" };

    private static Dictionary<int, int> Vector(string text)
    {
        var terms = new Dictionary<int, int>();
        foreach (var match in Word.EnumerateMatches(text))
        {
            var word = text.Substring(match.Index, match.Length);
            Add(word);
            foreach (var part in Parts.EnumerateMatches(word))
                if (part.Length > 1 && part.Length != word.Length) Add(word.Substring(part.Index, part.Length));
        }
        return terms;

        void Add(string term)
        {
            if (term.Length < 2 || Common.Contains(term)) return;
            int id = TermId(term);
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
        var extension = Path.GetExtension(path).ToLowerInvariant();
        IEnumerable<string> declarations = [];
        string[] memberNames = [];
        if (extension == ".cs")
        {
            // Parse only changed files. Method names are searchable, but a shared name
            // such as Run() is insufficient evidence of a dependency between files.
            var members = CSharpSyntaxTree.ParseText(text).GetRoot()
                .DescendantNodes(n => n is not BlockSyntax and not ArrowExpressionClauseSyntax);
            var types = members.OfType<BaseTypeDeclarationSyntax>().Where(t => !t.Identifier.IsMissing).ToArray();
            declarations = types.Where(t => t.Parent is not TypeDeclarationSyntax).Select(t => t.Identifier.ValueText);
            memberNames = types.Where(t => t.Parent is TypeDeclarationSyntax).Select(t => t.Identifier.ValueText)
                .Concat(members.OfType<MethodDeclarationSyntax>().Where(m => !m.Identifier.IsMissing)
                    .Select(m => m.Identifier.ValueText + "()")).Distinct().Take(512).ToArray();
        }
        else if (extension is ".js" or ".ts" or ".jsx" or ".tsx" or ".mjs" or ".cjs" or ".vue" or ".svelte"
                 or ".py" or ".go" or ".rs" or ".java" or ".kt" or ".swift" or ".dart" or ".php" or ".rb"
                 or ".cpp" or ".h" or ".hpp" or ".fs" or ".vb" or ".razor" or ".cshtml" or ".ps1" or ".sh")
            declarations = Declaration.Matches(text).Select(m => m.Groups[1].Value);
        var names = declarations.Where(name => name.Length > 0)
            .Prepend("file:" + Path.GetFileNameWithoutExtension(path)).Prepend("asset:" + Path.GetFileName(path))
            .Distinct().Take(128).ToArray();
        var assets = Path.GetExtension(path) is ".html" or ".cshtml" or ".razor" or ".vue" or ".svelte"
            ? Asset.Matches(text).Take(128).Select(m => "asset:" + m.Groups[1].Value) : [];
        if (path.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
            assets = ProjectReference.Matches(text).Take(128).Select(m => "asset:" + m.Groups[1].Value);
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        int scanned = 0;
        foreach (var match in Word.EnumerateMatches(text))
        {
            if (match.Length <= 2) continue;
            var term = text.Substring(match.Index, match.Length);
            if (Common.Contains(term)) continue;
            identifiers.Add(term);
            if (++scanned >= 8192 || identifiers.Count == 1024) break;
        }
        var refs = identifiers.Concat(Import.Matches(text).Take(128).Select(m => "file:" + m.Groups[1].Value))
            .Concat(assets).ToArray();
        return new(hash, names, memberNames, refs, chunks);
    }

    public Task<SourceContext> SearchAsync(string root, string query, CancellationToken ct, int maxHits = 6)
        => SearchAsync(root, query, ct, maxHits, false);

    public Task<SourceContext> SearchAsync(string root, string query, CancellationToken ct, int maxHits, bool preferUi)
        => ScanAsync(root, query, ct, Math.Clamp(maxHits, 1, 24), preferUi);

    /// <summary>All allowed chunks for graph retrieval, within the same file and character limits as search.</summary>
    public Task<SourceContext> SnapshotAsync(string root, CancellationToken ct)
        => ScanAsync(root, "", ct, 0, false);

    // A complete neighborhood for every indexed path, including empty and isolated files.
    // No file contents or absolute paths leave the scanner.
    public async Task<SourceMap> MapAsync(string root, CancellationToken ct)
    {
        SourceMap? map = null;
        await ScanAsync(root, "", ct, -1, false, value => map = value);
        return map!;
    }

    private async Task<SourceContext> ScanAsync(string root, string query, CancellationToken ct, int limit, bool preferUi, Action<SourceMap>? capture = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            try { return Search(root, query, ct, limit, preferUi, capture); }
            catch (Exception ex) when (ex is SourceChangedException or FileNotFoundException or DirectoryNotFoundException)
            {
                // An editor may have replaced a file between scanning and fetching its excerpt.
                ct.ThrowIfCancellationRequested();
                return Search(root, query, ct, limit, preferUi, capture);
            }
        }
        finally { _gate.Release(); }
    }

    private SourceContext Search(string root, string query, CancellationToken ct, int maxHits, bool preferUi, Action<SourceMap>? capture)
    {
        var snapshot = maxHits == 0 ? new Dictionary<string, string>() : null;
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var prior = _recent.FirstOrDefault(w => w.Root == root) ?? Load(root);
        var previous = prior?.Documents;
        var docs = new Dictionary<string, Document>(previous?.Count ?? 0, StringComparer.Ordinal);
        int reused = 0, length = 0, count = 0;
        bool limited = false;
        foreach (var path in SourceFiles.Enumerate(root, ct))
        {
            if (docs.Count >= MaxFiles) { limited = true; break; }
            var old = previous?.GetValueOrDefault(path);
            string? text;
            string hash;
            try
            {
                (hash, text) = SourceFiles.ReadIndexed(SourceFiles.Resolve(root, path), snapshot == null ? old?.Hash : null);
            }
            catch (Exception ex) when (ex is DecoderFallbackException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
            { continue; }
            var chars = text?.Length ?? old!.Chunks.Sum(c => c.Length);
            if (length + chars > MaxCharacters) { limited = true; break; }
            length += chars;
            if (snapshot != null) snapshot[path] = text!;
            if (old != null && old.Hash == hash)
            {
                docs[path] = old;
                reused++;
            }
            else docs[path] = Analyze(path, hash, text!);
            count += docs[path].Chunks.Count;
        }
        ct.ThrowIfCancellationRequested();
        var workspace = new Workspace(root, length, docs);
        var unchanged = previous?.Count == docs.Count && reused == docs.Count;
        var persisted = _directory != null && ((unchanged && File.Exists(CachePath(root))) || Save(workspace, ct));
        Remember(workspace);

        // Script-local names like "get" should never make every .NET property a dependency.
        // Explicit imports and asset links can still cross language boundaries.
        static bool Script(string p) => Path.GetExtension(p).ToLowerInvariant() is
            ".js" or ".ts" or ".jsx" or ".tsx" or ".mjs" or ".cjs" or ".vue" or ".svelte";

        // Only unique declarations/file stems can be inferred as targets. No quadratic file joins.
        var symbols = new Dictionary<(bool, string), string?>();
        foreach (var (path, doc) in docs)
        {
            var script = Script(path);
            foreach (var name in doc.Defines)
            {
                var key = (script && !name.Contains(':'), name);
                if (!symbols.TryAdd(key, path)) symbols[key] = null;
            }
        }
        var links = docs.Keys.ToDictionary(p => p, _ => new HashSet<string>());
        var outgoing = capture == null ? null : docs.Keys.ToDictionary(p => p, _ => new HashSet<string>());
        foreach (var (path, doc) in docs)
        {
            ct.ThrowIfCancellationRequested();
            var script = Script(path);
            foreach (var name in doc.References)
                if (symbols.GetValueOrDefault((script && !name.Contains(':'), name)) is string target && target != path)
                {
                    links[path].Add(target);
                    links[target].Add(path);
                    outgoing?[path].Add(target);
                }
        }

        if (capture != null)
        {
            var paths = docs.Keys.Order(StringComparer.Ordinal).ToArray();
            var ids = paths.Select((p, i) => (p, i)).ToDictionary(x => x.p, x => x.i);
            capture(new(paths, paths.Select(p => docs[p].Chunks.Count).ToArray(),
                paths.Select(p => links[p].Select(name => ids[name]).Order().ToArray()).ToArray(),
                reused, limited, persisted)
            {
                References = paths.Select(p => outgoing![p].Select(name => ids[name]).Order().ToArray()).ToArray(),
                Symbols = paths.Select(p => docs[p].Defines.Where(name => !name.Contains(':'))
                    .Concat(docs[p].Members).ToArray()).ToArray()
            });
            return new(docs.Count, count, links.Values.Sum(s => s.Count) / 2, reused, limited, []);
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
        var ranked = new List<(string Path, Chunk Chunk, double Score)>(Math.Min(count, docs.Count * 2));
        foreach (var (path, doc) in docs)
        {
            ct.ThrowIfCancellationRequested();
            var filename = Path.GetFileName(path);
            var boost = query.Contains(filename, StringComparison.OrdinalIgnoreCase) ? 20 :
                filename is "AGENTS.md" or "README.md" or "package.json" || filename.EndsWith(".csproj") ? 0.2 : 0;
            // The link bonus is constant per file. Only the two best chunks
            // can ever survive the diversity cap, even after applying that bonus.
            Chunk? first = null, second = null;
            double best = -1, runnerUp = -1;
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
                if (score > best)
                {
                    (second, runnerUp) = (first, best);
                    (first, best) = (chunk, score);
                }
                else if (score > runnerUp) (second, runnerUp) = (chunk, score);
            }
            if (first != null) ranked.Add((path, first, best));
            if (second != null) ranked.Add((path, second, runnerUp));
        }
        var seeds = ranked.OrderByDescending(x => x.Score).DistinctBy(x => x.Path).Take(3).ToArray();
        // A default README/project boost alone is not evidence for expanding to its neighbors.
        var near = seeds.Where(x => x.Score > 0 && terms.Any(x.Chunk.Terms.ContainsKey)).SelectMany(x => links[x.Path]).ToHashSet();
        var hits = new List<SourceHit>();
        var verified = new Dictionary<string, string>();
        foreach (var (path, chunk, _) in ranked.OrderByDescending(x => x.Score + (near.Contains(x.Path) ? 1 : 0)))
        {
            if (hits.Count == maxHits) break;
            if (!verified.TryGetValue(path, out var text))
            {
                (string Hash, string? Text) current;
                try { current = SourceFiles.ReadIndexed(SourceFiles.Resolve(root, path), null); }
                catch (Exception e) when (e is InvalidDataException or DecoderFallbackException)
                { throw new SourceChangedException(); }
                if (current.Hash != docs[path].Hash) throw new SourceChangedException();
                text = verified[path] = current.Text!;
            }
            hits.Add(new(path, chunk.Line, docs[path].Hash, text.Substring(chunk.Start, chunk.Length),
                links[path].Order(StringComparer.Ordinal).Take(5).ToArray()));
        }
        return new(docs.Count, count, links.Values.Sum(s => s.Count) / 2, reused, limited, hits.ToArray());
    }
}
