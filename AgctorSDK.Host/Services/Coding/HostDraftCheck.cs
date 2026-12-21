using AgctorSDK.CodeGraph.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Globalization;

namespace AgctorSDK.Host.Services.Coding;

// Compare Host sources in memory. Never evaluate the checkout's project files,
// load its assemblies, run generators/analyzers or emit executable code.
internal static class HostDraftCheck
{
    private const string Imports = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Net.Http.Json;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Microsoft.AspNetCore.Builder;
        global using Microsoft.AspNetCore.Hosting;
        global using Microsoft.AspNetCore.Http;
        global using Microsoft.AspNetCore.Routing;
        global using Microsoft.Extensions.Configuration;
        global using Microsoft.Extensions.DependencyInjection;
        global using Microsoft.Extensions.Hosting;
        global using Microsoft.Extensions.Logging;
        global using Orleans;
        global using Orleans.Hosting;
        global using Orleans.Runtime;
        """;

    private static readonly Lazy<MetadataReference[]> References = new(() =>
        ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "")
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Where(p => !Path.GetFileNameWithoutExtension(p).StartsWith("AgctorSDK.Host", StringComparison.OrdinalIgnoreCase))
        .Distinct(StringComparer.Ordinal)
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray());

    internal static CodingReview Compare(string root, CodingState state, CodingReview review, CancellationToken ct)
    {
        var edits = state.Changes.Where(c => c.Path.StartsWith(AgctorCheckout.Host, StringComparison.Ordinal)
            && c.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (state.Input.Multi || edits.Length == 0 || !AgctorCheckout.Matches(root)) return review;
        CodingReview Note(string title, params string[] lines) => review with
        {
            Summary = review.Summary + " " + title, Notes = [.. review.Notes, .. lines]
        };
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        var token = budget.Token;
        try
        {
            if (References.Value.Length == 0) return Note("Host C# check unavailable.");
            var syntax = new CSharpParseOptions(preprocessorSymbols: ["NET", "NET10_0", "NET10_0_OR_GREATER"]);
            SyntaxTree Parse(string path, string text) => CSharpSyntaxTree.ParseText(text, syntax, path, cancellationToken: token);
            var trees = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
            var host = Path.Combine(root, "AgctorSDK.Host");
            int length = 0;
            foreach (var file in SourceFiles.Enumerate(host, token))
            {
                if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
                var path = AgctorCheckout.Host + file;
                var text = SourceFiles.Read(SourceFiles.Resolve(root, path));
                length += text.Length;
                if (length > 8_000_000 || trees.Count >= 1500) return Note("Host C# check exceeded the source limit.");
                trees.Add(path, Parse(path, text));
            }
            var baseline = CSharpCompilation.Create("AgctorSDK.Host", trees.Values.Append(Parse("ImplicitUsings.g.cs", Imports)),
                References.Value, new CSharpCompilationOptions(OutputKind.ConsoleApplication, concurrentBuild: false));
            var draft = baseline;
            foreach (var edit in edits)
            {
                trees.TryGetValue(edit.Path, out var tree);
                var original = tree?.GetText(token).ToString();
                if ((original == null ? null : SourceFiles.Hash(original)) != edit.Hash)
                    return Note("Host C# check skipped because the source changed.");
                if (tree != null) draft = draft.RemoveSyntaxTrees(tree);
                if (!edit.Delete) draft = draft.AddSyntaxTrees(Parse(edit.Path, CodingWorkspace.Render(original, edit.Edits)));
            }

            // Existing generator-dependent errors can shift line numbers in the draft.
            // Count occurrences so a second identical error in the same file still surfaces.
            static string Key(Diagnostic d) => $"{d.Location.SourceTree?.FilePath}|{d.Id}|{d.GetMessage(CultureInfo.InvariantCulture)}";
            var previous = baseline.GetDiagnostics(token).Where(d => d.Severity == DiagnosticSeverity.Error)
                .GroupBy(Key).ToDictionary(g => g.Key, g => g.Count());
            var findings = new List<string>();
            foreach (var error in draft.GetDiagnostics(token).Where(d => d.Severity == DiagnosticSeverity.Error))
            {
                var key = Key(error);
                if (previous.GetValueOrDefault(key) > 0) { previous[key]--; continue; }
                var line = error.Location.GetLineSpan();
                findings.Add($"{line.Path}:{line.StartLinePosition.Line + 1} {error.Id} {error.GetMessage(CultureInfo.InvariantCulture).TakeText(250)}");
                if (findings.Count == 6) break;
            }
            const string scope = "Compared AGCTOR Host C# against saved source using running dependencies. Excludes Razor, generators, other projects and tests.";
            return findings.Count == 0 ? Note("No new Host C# errors detected.", scope)
                : Note("New Host C# errors detected.", scope) with { HostErrors = findings.ToArray() };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Note("Host C# check timed out."); }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException or BadImageFormatException)
        { return Note("Host C# check unavailable. Verify the draft in the sandbox."); }
    }
}
