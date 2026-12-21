using AgctorSDK.CodeGraph.Workspace;

namespace AgctorSDK.Host.Services.Coding;

public sealed record CodingReview(string Summary, int Files, int SyntaxChecks, int Deletions, string[] Notes)
{
    public string[]? HostErrors { get; init; }
}

internal sealed class DraftConflictException(string path, string reason)
    : IOException($"{path} {reason} No files were written.");

/// <summary>Replay the entire proposal against current sources before offering it for approval.</summary>
public static class CodingReviewer
{
    // Only before approval. Never substitute a new version during sandbox execution or a write.
    internal static string[] Refresh(string root, CodingState state, CancellationToken ct)
    {
        if (state.Applied || state.Disposition is not (null or "proposed"))
            throw new InvalidOperationException("Only an unmerged draft can be refreshed.");
        var candidate = new CodingState(state.Input) { Plan = state.Plan, Changes = [.. state.Changes] };
        var refreshed = new List<string>();
        for (var i = 0; i < candidate.Changes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var change = candidate.Changes[i];
            var path = change.Path;
            state.Input.Target(path);
            var source = CodingWorkspace.Original(root, path);
            var hash = source == null ? null : SourceFiles.Hash(source);
            if (hash == change.Hash) continue;
            if (source == null) throw new DraftConflictException(path, "is missing.");
            if (change.Hash == null) throw new DraftConflictException(path, "already exists.");
            if (change.Delete) throw new DraftConflictException(path, "changed since the deletion was proposed.");
            if (hash == change.ResultHash) throw new DraftConflictException(path, "already contains the proposed change.");
            if (HasConflictMarker(source)) throw new DraftConflictException(path, "has unresolved merge conflicts.");
            try
            {
                var result = CodingWorkspace.Render(source, change.Edits, out var undo);
                // A retained anchor can still match after an insertion has already been applied.
                var newline = source.Contains("\r\n") ? "\r\n" : "\n";
                foreach (var edit in change.Edits)
                {
                    var replacement = edit.Replace.ReplaceLineEndings(newline);
                    if (replacement.Contains(edit.Search.ReplaceLineEndings(newline), StringComparison.Ordinal) &&
                        source.Contains(replacement, StringComparison.Ordinal))
                        throw new DraftConflictException(path, "already contains a proposed insertion.");
                }
                if (change.Undo == null || change.ResultHash == null ||
                    !change.Undo.Select(u => u.Original.ReplaceLineEndings(newline)).SequenceEqual(undo.Select(u => u.Original)))
                    throw new DraftConflictException(path, "no longer matches the original edit sequence.");
                candidate.Changes[i] = change with
                {
                    Hash = hash, ResultHash = SourceFiles.Hash(result), Undo = undo,
                    Check = CodingWorkspace.Check(path, result)
                };
                refreshed.Add(path);
            }
            catch (Exception e) when (e is ArgumentException or System.Text.Json.JsonException or System.Xml.XmlException)
            {
                throw new DraftConflictException(path, "changed and the edit could not be replayed safely.");
            }
        }

        if (refreshed.Count == 0) return [];
        // Publish hashes and rollback offsets together, only after the entire batch passes review.
        var review = Inspect(root, candidate, ct);
        ct.ThrowIfCancellationRequested();
        state.Changes = candidate.Changes;
        state.Review = review with { Notes = [.. review.Notes, "Refreshed against newer source files."] };
        state.Visual = null;
        return refreshed.ToArray();
    }

    public static CodingReview Inspect(string root, CodingState state, CancellationToken ct)
    {
        var plan = state.Plan ?? throw new InvalidOperationException("Missing change plan.");
        CodingWorkspace.ValidatePlan(root, plan, state.Input);
        if (plan.Files.Length != state.Changes.Count)
            throw new InvalidOperationException("The draft does not cover every planned file.");

        int syntax = 0, deletions = 0;
        var paths = plan.Files.Select(f => f.Path.Normalize()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, change) in plan.Files.Zip(state.Changes))
        {
            ct.ThrowIfCancellationRequested();
            var path = file.Path;
            var operation = change.Delete ? "delete" : change.Hash == null ? "create" : "edit";
            if (change.Path != path || file.Operation != operation && (file.Operation != null || change.Delete))
                throw new InvalidOperationException($"Draft differs from the plan for {path}.");
            for (int slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                if (paths.Contains(path[..slash].Normalize()) || File.Exists(Path.Combine(root, path[..slash])))
                    throw new InvalidOperationException($"A file blocks the directory needed for {path}.");

            var source = CodingWorkspace.Original(root, path);
            if ((source == null ? null : SourceFiles.Hash(source)) != change.Hash)
                throw new IOException($"{path} changed during drafting. Retry the message.");
            if (change.Delete)
            {
                if (source == null || change.ResultHash != null || change.Edits is not [{ Replace: "" }] ||
                    change.Edits[0].Search != source)
                    throw new InvalidOperationException($"Deletion does not match the original {path}.");
                deletions++;
                continue;
            }

            var result = CodingWorkspace.Render(source, change.Edits, out var undo);
            if (SourceFiles.Hash(result) != change.ResultHash || change.Undo == null || !undo.SequenceEqual(change.Undo))
                throw new InvalidOperationException($"Cannot verify the change and rollback for {path}.");
            if (change.Edits.Any(edit => HasConflictMarker(edit.Replace)))
                throw new InvalidOperationException($"Draft contains merge conflict markers in {path}.");
            if (CodingWorkspace.Check(path, result) != "Text and patch checks only") syntax++;
        }

        int count = plan.Files.Length;
        var notes = new List<string> { "Plan, source versions and reversibility checked." };
        if (syntax > 0) notes.Add($"Syntax checked for {syntax} of {count - deletions} written files.");
        if (syntax + deletions < count) notes.Add($"{count - syntax - deletions} file(s) had text and patch checks only.");
        if (deletions > 0) notes.Add($"Merge will delete {deletions} file(s).");
        notes.Add("Project tests were not run during review.");
        return new(count == 1 ? "Reviewed 1 file." : $"Reviewed {count} files.", count, syntax, deletions, notes.ToArray());
    }

    private static bool HasConflictMarker(string text)
    {
        foreach (var line in text.AsSpan().EnumerateLines())
            if (line.StartsWith("<<<<<<< ", StringComparison.Ordinal) || line.StartsWith(">>>>>>> ", StringComparison.Ordinal))
                return true;
        return false;
    }
}
