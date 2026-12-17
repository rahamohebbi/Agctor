using System.Text.RegularExpressions;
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

    internal static bool Matches(VisualTarget target, CodingState state, IReadOnlyDictionary<string, string> files) =>
        target.App == "dotnet" && (target.Route == "/" || target.Route.Equals(Route, StringComparison.OrdinalIgnoreCase)) &&
        files.ContainsKey(target.Directory + Page) && files.ContainsKey(target.Directory + "wwwroot/" + Renderer) &&
        Regex.IsMatch(state.Input.Goal + " " + state.Plan?.Summary, @"\b(mermaid|diagrams?)\b", Options) &&
        state.Changes.Any(c => c.Path == target.Directory + Page ||
            c.Path.StartsWith(target.Directory + "wwwroot/", StringComparison.Ordinal));

    internal static (VisualTarget, SortedDictionary<string, string>) Create(VisualTarget target,
        IReadOnlyDictionary<string, string> files, IFileProvider? assets)
    {
        var page = files[target.Directory + Page];
        var web = target.Directory + "wwwroot/";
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

        // Respect which scripts the page actually loads. Including an unreferenced
        // draft script here would incorrectly make a missing control appear to work.
        var scripts = new List<string>();
        foreach (Match tag in Regex.Matches(page, """<script\s+[^>]*?\bsrc=["']~?/(js/dashboard/(?:chat-diagrams|code-graph)\.js)["']""",
                     Options, TimeSpan.FromMilliseconds(100)))
        {
            var path = tag.Groups[1].Value;
            if (!files.TryGetValue(web + path, out var source)) continue;
            bundle[path] = source;
            scripts.Add($"<script src=\"/{path}\"></script>");
        }
        if (!bundle.ContainsKey(Renderer))
            throw new InvalidOperationException("The CodeGraph page does not load the diagram renderer. Check its script reference.");
        var styles = Regex.Matches(page, @"<style\b[^>]*>.*?</style>", Options | RegexOptions.Singleline,
            TimeSpan.FromMilliseconds(100)).Select(m => m.Value);
        if (files.TryGetValue(web + "css/coding.css", out var css)) bundle["css/coding.css"] = css;
        bundle["index.html"] = $$"""
            <!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width">
            <link rel="stylesheet" href="/css/coding.css">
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
