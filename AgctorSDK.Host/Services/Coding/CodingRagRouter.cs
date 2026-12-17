using System.Text.RegularExpressions;
using AgctorSDK.Core.Rag;

namespace AgctorSDK.Host.Services.Coding;

public sealed record CodingRoute(string Source, string Reason, string? Memory = null);
public sealed record CodingEvidence(string Provider, string? Source, string Text);

// The routing specialist uses local rules so selection works offline and does not spend a model turn.
// Select from project-authorized collections only. No prompt can enable an external provider.
public sealed class CodingRagRouter(IConfiguration config, IRagProviderAdapterFactory? providers)
{
    public const string Direct = "CodeGraph";
    public const string Hybrid = "CodeGraph hybrid";

    // A request to change a diagram viewer needs the rendering code, even when
    // the attached screenshot happens to show an architecture diagram.
    internal static bool TargetsUiChange(CodingRequest input, string? feedback)
    {
        var goal = input.Goal + " " + feedback;
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        return Regex.IsMatch(goal, @"\b(buttons?|toolbar|renderer|viewer|controls?|full[ -]?screen|zoom|dropdown|modal|widget|layout|styling|css)\b", options)
            && (input.Mode == "edit" || Regex.IsMatch(goal, @"\b(add|change|edit|fix|implement|improve|move|remove|replace|update)\b", options));
    }

    private string? Collection(CodingRequest input, string id)
    {
        if (input.Multi || input.Project.Contains(':')) return null;
        var mappings = config.GetSection("Agctor:Coding:RagCollections").GetChildren();
        var project = mappings.FirstOrDefault(p => p.Key.Equals(input.Project, StringComparison.Ordinal));
        return project?[id];
    }

    public CodingRoute Decide(CodingRequest input, string? feedback = null)
    {
        var goal = input.Goal + " " + feedback;
        bool Has(string pattern) => Regex.IsMatch(goal, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(100));
        bool Enabled(string provider) => !string.IsNullOrWhiteSpace(Collection(input, provider)) &&
            providers?.IsProviderAvailable(provider) == true;
        bool history = Has(@"\b(history|historical|timeline|regression|previously|when did|what changed|why (did|was|were)|commits?)\b");
        bool memory = Has(@"\b(remember|decisions?|agreed|prior|conventions?|last time|past discussions?)\b");
        bool docs = Has(@"\b(docs?|documentation|guides?|specifications?|requirements?|polic(y|ies)|standards?)\b");
        bool broad = input.Multi || input.Mode == "review" || history || memory || docs ||
            !TargetsUiChange(input, feedback) &&
            Has(@"\b(architecture|overview|workflows?|flows?|dependencies|downstream|upstream|impact|across|codebase|repository|mermaid|diagram|trace|refactor|integrat(e|ion)|interact|end.to.end|review|project about|how does|how do|affected|callers?)\b");

        if (broad)
        {
            string? provider = history && Enabled(RagProviderIds.Graphiti) ? RagProviderIds.Graphiti
                : memory && Enabled(RagProviderIds.Cognee) ? RagProviderIds.Cognee
                : docs && Enabled(RagProviderIds.LightRag) ? RagProviderIds.LightRag
                : (history || memory || docs) && Enabled(RagProviderIds.GraphRagZero) ? RagProviderIds.GraphRagZero
                : null;
            var purpose = provider switch
            {
                RagProviderIds.Graphiti => "Trace changes over time against live source.",
                RagProviderIds.Cognee => "Compare project decisions with current code.",
                RagProviderIds.LightRag => "Compare indexed documentation with current code.",
                RagProviderIds.GraphRagZero => "Include local project memory alongside live code.",
                _ when history || memory || docs => "No matching memory collection enabled. Search connected source files.",
                _ => "Cover related files and distinct topics across the project."
            };
            return new(RagProviderIds.GraphRagZero, purpose, provider);
        }
        if (Has(@"\b[\w-]+\.(cs|cshtml|razor|tsx?|jsx?|py|go|rs|java|json|md|sql|css|html|yml|yaml)\b|\b(find|locate|rename|definition|where is)\b")
            || Regex.IsMatch(goal, @"\b[A-Za-z]+[a-z][A-Z]\w+\b"))
            return new(Direct, "Prioritize exact names and source references.");
        return new(Hybrid, "Rank focused matches by terms and optional Ollama similarity.");
    }

    public async Task<(CodingEvidence[] Evidence, string? Status)> RetrieveMemoryAsync(
        CodingRequest input, CodingRoute route, CancellationToken ct)
    {
        if (route.Memory is not { } id) return ([], null);
        string fallback = id + " unavailable. Used live source only.";
        var collection = Collection(input, id);
        if (string.IsNullOrWhiteSpace(collection) || providers == null) return ([], fallback);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var adapter = providers.CreateProvider(id);
            var health = await adapter.GetHealthAsync(budget.Token).WaitAsync(budget.Token);
            if (health.Status is RagHealthStatus.Unavailable or RagHealthStatus.NotConfigured) return ([], fallback);
            // Never forward source excerpts, project paths, history, attachments or test logs.
            var response = await adapter.QueryAsync(new(input.Goal, collection, 3), budget.Token).WaitAsync(budget.Token);
            if (!string.IsNullOrWhiteSpace(response.Error)) return ([], fallback);
            var evidence = response.Chunks.Where(c => !string.IsNullOrWhiteSpace(c.Text)).Take(3)
                .Select(c => new CodingEvidence(id, c.SourcePath?.TakeText(160), c.Text.TakeText(800))).ToArray();
            return (evidence, evidence.Length == 0 ? id + " returned no evidence. Used live source only."
                : $"{id} supplied {evidence.Length} memory excerpts.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            return ([], fallback);
        }
    }
}
