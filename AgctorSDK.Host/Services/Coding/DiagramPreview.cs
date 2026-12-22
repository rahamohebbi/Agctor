using System.Text.RegularExpressions;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Host.Services.Sandboxes;
using Microsoft.Extensions.FileProviders;

namespace AgctorSDK.Host.Services.Coding;

// A clean sandbox has no conversations. Exercise the actual diagram renderer on a
// fixed example without copying chat history, credentials or backend dependencies.
internal static class DiagramPreview
{
    private const string Page = "Pages/Dashboard/CodeGraph.cshtml";
    private const string Renderer = "js/dashboard/chat-diagrams.js";
    private const string Library = "lib/mermaid/mermaid.tiny-12.2.0.js";
    private const string Sanitizer = "lib/dompurify/purify.min.js";
    private const string Route = "/Dashboard/CodeGraph";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // The same component profile grounds the agent's search, plan and isolated preview.
    private static string TaskText(CodingState state)
    {
        var goal = state.Input.Goal;
        var previous = state.History.LastOrDefault();
        if (previous != null && goal.Length < 100 &&
            Regex.IsMatch(goal, @"\b(it|this|that|same|again|changes|go ahead|still|retry)\b", Options))
            goal += " " + previous.User;
        return goal;
    }

    internal static bool Requested(CodingState state)
    {
        var goal = TaskText(state);
        return Regex.IsMatch(goal, @"\b(mermaid|diagrams?)\b", Options) &&
            CodingRagRouter.TargetsUiChange(state.Input with { Goal = goal }, state.Feedback);
    }

    internal static string SearchTerms => "chat-diagrams.js CodeGraph.cshtml chat-diagrams.css mermaid.render toolbar";

    // The top matches may miss the actual script tag or toolbar. Show both to the planner.
    internal static SourceContext Ground(string root, CodingState state, SourceContext context)
    {
        if (!Requested(state)) return context;
        var owner = context.Hits.FirstOrDefault(h => h.Path.EndsWith("wwwroot/" + Renderer, StringComparison.Ordinal));
        if (owner == null) return context;
        var app = owner.Path[..^("wwwroot/" + Renderer).Length];
        var pagePath = app + Page;
        state.Input.Target(pagePath);
        if (CodingWorkspace.Original(root, pagePath) is not { } page || !ScriptReferences(page).Contains(Renderer) ||
            CodingWorkspace.Original(root, owner.Path) is not { } script || SourceFiles.Hash(script) != owner.Hash)
            return context;
        var limit = Math.Max(context.Hits.Length, Math.Max(6, state.Input.ProjectNames.Length + 1));
        var cap = 10800 / limit;
        SourceHit Excerpt(string path, string text, int position, string related)
        {
            var start = Math.Max(0, position - cap / 2);
            if (start > 0 && text.IndexOf('\n', start, position - start) is var line && line >= 0) start = line + 1;
            return new(path, 1 + text.AsSpan(0, start).Count('\n'), SourceFiles.Hash(text),
                text.Substring(start, Math.Min(text.Length - start, cap)), [related]);
        }
        var toolbar = script.IndexOf("toolbar.append", StringComparison.Ordinal);
        var pinned = new[] { toolbar < 0 ? owner : Excerpt(owner.Path, script, toolbar, pagePath),
            Excerpt(pagePath, page, page.IndexOf(Renderer, StringComparison.Ordinal), owner.Path) };
        var others = context.Hits.Where(h => h.Path != pagePath && h.Path != owner.Path &&
            (h.Path != app + "wwwroot/js/dashboard/code-graph.js" || ScriptReferences(page).Contains("js/dashboard/code-graph.js")));
        // Keep the first hit for every other attached project.
        if (state.Input.Multi) others = others.OrderBy(h => state.Input.Target(h.Path) == state.Input.Target(owner.Path));
        return context with { Hits = pinned.Concat(others).Take(limit)
            .Select(h => h with { Excerpt = h.Excerpt.TakeText(cap) }).ToArray() };
    }

    internal static void ValidatePlan(string root, CodingState state, CodingPlan plan)
    {
        if (!Requested(state) || !Regex.IsMatch(TaskText(state), @"\b(button|control|full[ -]?screen|toolbar)\b", Options)) return;
        var owners = state.Context!.Hits.Select(h => h.Path).Distinct()
            .Where(p => p.EndsWith("wwwroot/" + Renderer, StringComparison.Ordinal)).ToArray();
        if (owners.Length != 1) return;
        var owner = owners[0];
        var web = owner[..^Renderer.Length];
        var pagePath = web[..^"wwwroot/".Length] + Page;
        state.Input.Target(pagePath);
        if (plan.Files.Any(f => f.Path == owner) || CodingWorkspace.Original(root, pagePath) is not { } page) return;
        var scripts = ScriptReferences(page).Select(s => web + s).ToHashSet(StringComparer.Ordinal);
        if (!scripts.Contains(owner)) return;
        var unused = plan.Files.FirstOrDefault(f => f.Path.StartsWith(web, StringComparison.Ordinal) &&
            f.Path.EndsWith(".js", StringComparison.Ordinal) && !scripts.Contains(f.Path));
        if (unused != null)
            throw new ArgumentException($"The chat toolbar is built in {owner}. Edit that renderer. {pagePath} does not load {unused.Path}.");
    }

    private static IEnumerable<string> ScriptReferences(string page) =>
        Regex.Matches(page, """<script\s+[^>]*?\bsrc=["']~?/(js/[\w./-]+\.js)["']""",
            Options, TimeSpan.FromMilliseconds(100)).Select(m => m.Groups[1].Value);

    internal static bool Matches(VisualTarget target, CodingState state, IReadOnlyDictionary<string, string> files) =>
        target.App == "dotnet" && (target.Route == "/" || target.Route.Equals(Route, StringComparison.OrdinalIgnoreCase)) &&
        files.ContainsKey(target.Directory + Page) && files.ContainsKey(target.Directory + "wwwroot/" + Renderer) &&
        Regex.IsMatch(state.Input.Goal + " " + state.Plan?.Summary, @"\b(mermaid|diagrams?)\b", Options) &&
        state.Changes.Any(c => c.Path == target.Directory + Page ||
            c.Path.StartsWith(target.Directory + "wwwroot/", StringComparison.Ordinal));

    internal static SortedDictionary<string, string> BundledAssets(IFileProvider? assets)
    {
        var library = assets?.GetFileInfo(Library);
        if (library is not { Exists: true, Length: > 0 and <= 4_000_000 })
            throw new InvalidOperationException("The bundled Mermaid library is missing from the AGCTOR host.");
        using var reader = new StreamReader(library.CreateReadStream());
        var bundle = new SortedDictionary<string, string>(StringComparer.Ordinal) { [Library] = reader.ReadToEnd() };
        var sanitizer = assets!.GetFileInfo(Sanitizer);
        if (!sanitizer.Exists || sanitizer.Length is <= 0 or > 250_000)
            throw new InvalidOperationException("The diagram sanitizer is missing from the AGCTOR host.");
        using var purifier = new StreamReader(sanitizer.CreateReadStream());
        bundle[Sanitizer] = purifier.ReadToEnd();
        return bundle;
    }

    internal static (VisualTarget, SortedDictionary<string, string>) Create(VisualTarget target,
        IReadOnlyDictionary<string, string> files, IFileProvider? assets)
    {
        var page = files[target.Directory + Page];
        var web = target.Directory + "wwwroot/";
        var bundle = BundledAssets(assets);
        // Respect which scripts the page actually loads. Including an unreferenced
        // draft script here would incorrectly make a missing control appear to work.
        var scripts = new List<string>();
        foreach (var path in ScriptReferences(page))
        {
            if (path is not (Renderer or "js/dashboard/code-graph.js")) continue;
            if (!files.TryGetValue(web + path, out var source)) continue;
            bundle[path] = source;
            scripts.Add($"<script src=\"/{path}\"></script>");
        }
        if (!bundle.ContainsKey(Renderer))
            throw new InvalidOperationException("The CodeGraph page does not load the diagram renderer. Check its script reference.");
        var styles = Regex.Matches(page, @"<style\b[^>]*>.*?</style>", Options | RegexOptions.Singleline,
            TimeSpan.FromMilliseconds(100)).Select(m => m.Value);
        var links = new List<string>();
        foreach (var path in new[] { "css/chat-diagrams.css", "css/coding.css" })
            if (files.TryGetValue(web + path, out var css) && (path == "css/coding.css" || page.Contains("/" + path, StringComparison.Ordinal)))
            {
                bundle[path] = css;
                links.Add($"<link rel=\"stylesheet\" href=\"/{path}\">");
            }
        bundle["index.html"] = $$"""
            <!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width">
            {{string.Join("\n", links)}}
            {{string.Join("\n", styles)}}
            </head><body>
            <main id="coding" style="display:block;height:auto;min-height:0;max-width:860px;margin:5vh auto;padding:16px">
            <div class="cc-markdown"><pre><code class="language-mermaid">flowchart TD
                A[Client] --&gt; B[API]
                B --&gt; C[Database]
                B --&gt; D[Worker]</code></pre></div>
            </main>
            <script src="/{{Sanitizer}}"></script>
            {{string.Join("\n", scripts)}}
            <script>window.AgctorDiagrams.enhance(document.getElementById('coding'));</script>
            </body></html>
            """;
        return (target with { App = "diagram", Directory = "", Entry = "index.html", Route = Route }, bundle);
    }
}
