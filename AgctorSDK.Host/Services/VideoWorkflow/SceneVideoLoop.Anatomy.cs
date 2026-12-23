using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Utils;
using AgctorSDK.Core.Workflows;
using System.Text.RegularExpressions;

namespace AgctorSDK.Host.Services.VideoWorkflow;

public sealed record SceneAnatomyRequest(string ProjectId, string StoryId, string ShotId, string ExpectedRevision,
    int? Slot, string[] EntityIds, string[] PriorShotIds);
public sealed record SceneAnatomySubject(string Id, string Name, string? Design);
public sealed record SceneAnatomyImage(string Image, string? EntityId, string? ShotId, int? Slot);
public sealed record SceneAnatomyFinding(int Subject, string Status, string Description, int[] Images);

public sealed partial class SceneVideoLoop
{
    // The visual critic proposes descriptions. The Director verifies each citation against the actual
    // shot cast and computes provenance itself. No image bytes or model instructions enter run state.
    internal static SceneAnatomyObservation[] SupportedAnatomy(SceneAnatomySubject[] cast, SceneAnatomyImage[] images,
        IReadOnlyDictionary<string, string[]> priorCast, SceneAnatomyFinding[] findings)
    {
        var accepted = new List<SceneAnatomyObservation>();
        foreach (var group in findings.Where(f => f != null).GroupBy(f => f.Subject))
        {
            if (group.Key < 1 || group.Key > cast.Length || group.Count() != 1) continue;
            var actor = cast[group.Key - 1];
            var item = group.Single();
            var description = item.Description?.Trim();
            if (item.Status != "clear" || string.IsNullOrEmpty(description) || description.Length > 300 ||
                description.Any(char.IsControl) || description.IndexOfAny(['<', '>']) >= 0 ||
                item.Images is not { Length: > 0 } || item.Images.Any(i => i < 1 || i > images.Length)) continue;
            var cited = item.Images.Distinct().Select(i => images[i - 1]).ToArray();
            if (cited.Any(i => i.EntityId != null ? i.EntityId != actor.Id :
                i.ShotId == null || !priorCast.TryGetValue(i.ShotId, out var ids) || !ids.Contains(actor.Id))) continue;
            var reference = cited.Any(i => i.EntityId == actor.Id);
            if (!reference && cited.Select(i => i.Image).Distinct().Count() < 2) continue;
            // Several close-ups can all show the same hand. A partial view
            // cannot establish permanent anatomy or block a later, clearer view.
            if (!reference && Regex.IsMatch(description,
                @"\b(?:visible (?:[\p{L}-]+ ){0,4}(?:arm|hand)|(?:arm|hand) (?:is )?visible)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) continue;
            var sources = new List<string>();
            if (reference) sources.Add("reference image");
            sources.AddRange(cited.Where(i => i.Slot != null).Select(i => i.Slot).Distinct().Order().Select(s => $"clip {s}"));
            accepted.Add(new(actor.Id, description, string.Join(", ", sources)));
        }
        return accepted.ToArray();
    }

    private async Task InspectAnatomyAsync(AgentRun run, SceneVideoState state, SceneVideoClip clip,
        SceneWorkspace workspace, CancellationToken ct)
    {
        clip.AnatomyChecked = true;
        if (!state.ProductionEnabled || production == null || critic == null || state.ProjectId == null ||
            state.StoryId == null || clip.RenderAttempt != 1 || clip.SubmittedAt != null ||
            workspace.Prompts?.Any(p => p.Id == clip.ShotId) != true) return;
        var cast = SceneVideoPromptBuilder.Participants(workspace, clip.ShotId)
            .Where(e => e.Kind == "Character" && e.Anatomy == null &&
                !workspace.History.Any(f => f.EntityId == e.Id && f.Property == "anatomy"))
            .Take(4).Select(e => new SceneAnatomySubject(e.Id, e.Name,
                e.Studio?.Defaults.GetValueOrDefault("description")?.Truncate(240))).ToArray();
        if (cast.Length == 0) return;
        var slot = FilmSlot(state);
        var ids = cast.Select(a => a.Id).ToArray();
        var previous = workspace.Prompts.Where(p => p.Id != clip.ShotId)
            .ToDictionary(p => p.Id, p => SceneVideoPromptBuilder.Participants(workspace, p.Id)
                .Select(e => e.Id).Intersect(ids).ToArray());
        var priorIds = previous.Where(p => p.Value.Length > 0).Select(p => p.Key).ToArray();
        if (priorIds.Length == 0 && !workspace.Entities.Any(e => ids.Contains(e.Id) && e.Studio != null)) return;
        try
        {
            using var role = SceneVideoTrace.SwitchRole(SceneVideoRoles.VisualCritic);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(90));
            var evidence = await production.AnatomyEvidenceAsync(run.Id, new(state.ProjectId, state.StoryId,
                clip.ShotId, state.WorkspaceRevision, slot, ids, priorIds), budget.Token);
            var images = evidence.Where(i => i?.Image is { Length: > 0 and <= 800000 } &&
                (i.EntityId != null ? ids.Contains(i.EntityId) && i.Slot == null && i.ShotId == null :
                    i.Slot is > 0 && (slot == null || i.Slot < slot) && priorIds.Contains(i.ShotId)))
                .Take(8).ToArray();
            if (images.Length == 0) return;
            var findings = await critic.InspectAnatomyAsync(cast, images, budget.Token);
            var supported = SupportedAnatomy(cast, images, previous, findings);
            if (supported.Length > 0) clip.PendingAnatomy = supported;
            else SceneDirectorRecovery.Record(state, "anatomy", "Keep the existing character design",
                "The images did not clearly establish body structure.", "Continue without guessing.", index: state.Current);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            log.LogWarning("Anatomy inspection unavailable for run {RunId} ({Error})", run.Id, ex.GetType().Name);
            SceneDirectorRecovery.Record(state, "anatomy", "Keep the existing character design",
                "Visual inspection was unavailable.", "Continue with saved references and script.", index: state.Current);
        }
    }

    // The approved observations are checkpointed before the write. A restart between the write
    // and the run checkpoint can adopt only that exact change, never a concurrent creator edit.
    private async Task<string> RememberAnatomyAsync(AgentRun run, SceneVideoState state, SceneVideoClip clip, CancellationToken ct)
    {
        var observations = clip.PendingAnatomy!;
        var workspace = await ReadMemory(run.WorkspaceId, ct);
        if (ScenePromptReducer.Revision(workspace) == state.WorkspaceRevision)
        {
            try
            {
                using var role = SceneVideoTrace.SwitchRole(SceneVideoRoles.Memory);
                workspace = await SceneVideoTrace.InvokeAsync("Scene Memory", "memory", "Character anatomy",
                    "Save visually confirmed anatomy", () => memory.LearnAnatomyAsync(run.WorkspaceId,
                        state.WorkspaceRevision, observations, ct));
            }
            catch (System.Data.DBConcurrencyException) { AskConflict(run); return "Scene Memory changed during inspection."; }
        }
        else
        {
            var before = workspace with { Entities = workspace.Entities.Select(e => observations.Any(o =>
                o.EntityId == e.Id && o.Description == e.Anatomy && o.Source == e.AnatomySource)
                ? e with { Anatomy = null, AnatomySource = null } : e).ToArray() };
            if (ScenePromptReducer.Revision(before) != state.WorkspaceRevision)
            { AskConflict(run); return "Scene Memory changed during inspection."; }
        }
        state.WorkspaceRevision = ScenePromptReducer.Revision(workspace);
        clip.VideoPrompt = SceneVideoPromptBuilder.Prepare(workspace, clip.ShotId, state.WorkspaceRevision).Prompt;
        clip.PendingAnatomy = null;
        var sources = string.Join(", ", observations.Select(o =>
            $"{workspace.Entities.Single(e => e.Id == o.EntityId).Name} from {o.Source}"));
        SceneDirectorRecovery.Record(state, "anatomy", "Remember character anatomy", sources,
            "Updated Scene Memory and the render prompt.", index: state.Current);
        return $"Learned anatomy for {sources}. Updated Scene Memory before rendering.";
    }
}
