using System.Text.RegularExpressions;
using AgctorSDK.CodeGraph.Workspace;

namespace AgctorSDK.Host.Services.Coding;

// Match source layout, never a folder name or a model's assertion of identity.
internal static class AgctorCheckout
{
    internal const string Host = "AgctorSDK.Host/";
    internal const string HostProject = Host + "AgctorSDK.Host.csproj";
    internal const string Tests = "AgctorSDK.Host.IntegrationTests/";
    internal const string TestProject = Tests + "AgctorSDK.Host.IntegrationTests.csproj";
    private const string Coding = Host + "Services/Coding/";
    private const string Dashboard = Host + "wwwroot/js/dashboard/";

    internal static bool Matches(string root)
    {
        try
        {
            return File.Exists(Path.Combine(root, "Agctor.sln")) &&
                File.Exists(SourceFiles.Resolve(root, "Agctor.sln")) &&
                File.Exists(SourceFiles.Resolve(root, HostProject)) &&
                File.Exists(SourceFiles.Resolve(root, Coding + "CodingTeam.cs"));
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
    }

    // Pair implementation with its regression suite. Keep room for live RAG results.
    private static readonly (string Topic, string[] Files)[] Areas =
    [
        (@"git|branches?|commits?|push|pull", [Coding + "RepositoryRequest.cs", Coding + "CodingRepository.cs", Tests + "CodingRepositoryTests.cs"]),
        (@"mermaid|diagram renderer", [Dashboard + "chat-diagrams.js", Host + "Pages/Dashboard/CodeGraph.cshtml", Tests + "VisualCheckTests.cs"]),
        (@"visual (?:qa|inspector|checks?)|screenshots?", [Coding + "VisualWorkflow.cs", Dashboard + "coding-inspector.js", Tests + "VisualCheckTests.cs"]),
        (@"microsandbox|sandbox|test runner", [Coding + "ProjectChecks.cs", Host + "Services/Sandboxes/SandboxService.cs", Tests + "SandboxTests.cs"]),
        (@"ollama|model picker|model selection", [Host + "Services/Models/OllamaServers.cs", Dashboard + "ollama-picker.js", Tests + "OllamaServersTests.cs"]),
        (@"context window|chat memory|chat history", [Coding + "CodingMemory.cs", Dashboard + "coding-context.js", Tests + "CodingConversationTests.cs"]),
        (@"retrieval|rag|graphrag|embeddings?|vectorization|indexer", [Coding + "CodingRetrieval.cs", Coding + "CodingRagRouter.cs", Tests + "CodingRagRouterTests.cs"]),
        (@"agent graph|agent activity", [Dashboard + "agent-run-graph.js", Dashboard + "coding.js", Host + "wwwroot/css/agent-run-graph.css"]),
        (@"photos?|image attachments?", [Coding + "CodingPhotos.cs", Dashboard + "coding-photos.js", Tests + "CodingPhotoTests.cs"]),
        (@"composer|coding (?:page|ui|chat)|project (?:picker|selection)|chat (?:ui|page)", [Host + "Pages/Dashboard/_Coding.cshtml", Dashboard + "coding.js", Host + "wwwroot/css/coding.css"]),
        (@"patch(?:es)?|file editor|file agent|rollback", [Coding + "CodingFileAgent.cs", Coding + "CodingWorkspace.cs", Tests + "CodingFileAgentTests.cs"]),
        (@"coding agents?|tech lead|planner|coder|reviewer|coding (?:system|workflow|team)", [Coding + "CodingTeam.cs", Coding + "CodingModel.cs", Tests + "CodingHarnessTests.cs"])
    ];

    internal static SourceContext Ground(string root, CodingState state, SourceContext context, CancellationToken ct)
    {
        if (!Matches(root)) return context;
        var input = state.Input;
        var prefix = input.Multi ? input.Project + "/" : "";
        var goal = input.Goal;
        if (goal.Length < 100 && Regex.IsMatch(goal, @"\b(those|these|again|that|it|go ahead)\b", RegexOptions.IgnoreCase))
            goal += " " + state.History.LastOrDefault()?.User;
        var area = Areas.FirstOrDefault(a => Regex.IsMatch(goal, @"\b(?:" + a.Topic + @")\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        var anchors = new List<SourceHit>();
        var limit = Math.Max(context.Hits.Length, Math.Max(6, input.ProjectNames.Length + 2));
        var cap = 10800 / limit;
        // Honor exact source paths before suggested files. Neither memory nor the model
        // can extend the source policy or move the lookup to a different checkout.
        var named = Regex.Matches(input.Goal, @"(?<![\w./\\-])(?:Agctor[\w.]+/|docs/)[\w./-]+\w")
            .Select(m => m.Value).Take(4);
        foreach (var path in named.Concat(area.Files ?? []).Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var hit = context.Hits.FirstOrDefault(h => h.Path == prefix + path);
            if (hit != null) anchors.Add(hit with { Excerpt = hit.Excerpt.TakeText(cap) });
            else
            {
                string? source;
                try { source = CodingWorkspace.Original(root, path); }
                catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException)
                { continue; }
                if (string.IsNullOrWhiteSpace(source)) continue;
                var window = CodingModel.SourceWindow(source, new(path, goal), null, cap);
                anchors.Add(new(prefix + path, window.Line, SourceFiles.Hash(source), window.Text!, []));
            }
            if (anchors.Count == 3) break;
        }
        if (anchors.Count == 0) return context;
        var remaining = context.Hits.Where(h => !anchors.Any(a => a.Path == h.Path));
        if (input.Multi) remaining = remaining.OrderBy(h => input.Target(h.Path) == input.Project);
        return context with
        {
            Hits = anchors.Concat(remaining).Take(limit)
                .Select(h => h with { Excerpt = h.Excerpt.TakeText(cap) }).ToArray(),
            Ranking = context.Ranking + " · AGCTOR source and tests"
        };
    }
}
