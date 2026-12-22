using AgctorSDK.Host.Services.Models;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Workflows;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AgctorSDK.Host.Services.Coding;

public sealed record CodingRequest(string Project, bool Create, string Goal, string? Model, string RequestId, string? ServerId = null,
    string? Mode = null, string? ParentId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] byte[][]? Images = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Projects = null)
{
    [JsonIgnore] public string[] ProjectNames => Projects ?? [Project];
    [JsonIgnore] public bool Multi => Projects is { Length: > 1 };

    public string Target(string path)
    {
        if (!Multi) return Project;
        int slash = path.IndexOf('/');
        if (slash <= 0 || !ProjectNames.Contains(path[..slash], StringComparer.Ordinal))
            throw new ArgumentException("Prefix each file with the exact name of an attached project and a slash.");
        return path[..slash];
    }
}
public sealed record CodingTurn(string User, string Assistant);
public sealed record UndoRange(int Offset, int Length, string Original);
public sealed record ContextUsage(string Agent, int Window, int PromptTokens, int OutputTokens, bool Estimated);
public sealed record VisionReport(string Observations, string SearchTerms);
public sealed record ChatDecision(string Intent, string Answer);
public sealed record FileTask(string Path, string Instruction, string? Operation = null);
public sealed record CodingPlan(string Summary, FileTask[] Files)
{
    public string? VisualPath { get; init; }
}
public sealed record Edit(string Search, string Replace);
public sealed record Patch(Edit[] Edits);
public sealed record Proposal(string Path, string? Hash, Edit[] Edits, string Check, string? ResultHash,
    UndoRange[]? Undo = null, bool Delete = false, UnixFileMode? Mode = null);
public sealed class CodingState(CodingRequest input)
{
    public CodingRequest Input { get; set; } = input;
    public int PhotoCount { get; init; }
    // The window belongs to one model call. Never sum windows across specialists or turns.
    public ContextUsage? Usage { get; set; }
    public VisualCheck? Visual { get; set; }
    public VisionReport? Vision { get; set; }
    public OllamaServer? Server { get; set; }
    public CodingRoute? Route { get; set; }
    public CodingEvidence[] Evidence { get; set; } = [];
    public string? Retrieval { get; set; }
    public SourceContext? Context { get; set; }
    public string? ThreadId { get; set; }
    public string? Answer { get; set; }
    public string? Disposition { get; set; }
    public string? Suite { get; set; }
    public CodingTurn[] History { get; set; } = [];
    public ChatRecall? Recall { get; set; }
    public CodingReview? Review { get; set; }
    public CodingPlan? Plan { get; set; }
    public List<Proposal> Changes { get; set; } = [];
    public string? Feedback { get; set; }
    public string? Error { get; set; }
    public int Attempts { get; set; }
    public bool Applied { get; set; }
    public Sandboxes.SandboxApproval? Sandbox { get; set; }
    public string? Test { get; set; }
    public string? Output { get; set; }
    public string? GitFingerprint { get; set; }
    public static CodingState Read(AgentRun run) => run.State.Deserialize<CodingState>(JsonSerializerOptions.Web)!;
}

public sealed class CodingWorkspace(IConfiguration configuration)
{
    public string Root { get; } = Path.GetFullPath(configuration["Agctor:Coding:Root"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Projects"));
    // Keep source-bearing checkpoints out of the public scenario runs API.
    private static string Database(IConfiguration configuration) => configuration["Agctor:Coding:StorePath"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Agctor", "coding.db");
    internal string IndexDirectory => Database(configuration) + ".source-index";
    private readonly Lazy<SqliteAgentRunStore> _store = new(() => new(Database(configuration)));
    private readonly Lazy<ChatProjectStore> _selections = new(() => new(Database(configuration)));
    internal CodingScreenshots Screenshots { get; } = new(Database(configuration));
    internal ChatProjectStore Selections => _selections.Value;
    public bool HasDatabase => File.Exists(Database(configuration));
    public SqliteAgentRunStore Store => _store.Value;
    public SemaphoreSlim Signal { get; } = new(0, 1);
    public void Wake() { try { Signal.Release(); } catch (SemaphoreFullException) { } }

    public string Project(string project)
    {
        if (string.IsNullOrWhiteSpace(project) || !SourceFiles.Allowed(project))
            throw new ArgumentException("Choose a project folder under the coding root.");
        var path = Path.Combine(Root, project);
        if (SourceFiles.Linked(Root) || SourceFiles.Linked(path) || File.Exists(path))
            throw new ArgumentException("Choose a regular project folder.");
        return path;
    }

    public IEnumerable<string> Projects() => Directory.Exists(Root) && !SourceFiles.Linked(Root)
        ? Directory.EnumerateDirectories(Root).Where(p => SourceFiles.Allowed(Path.GetFileName(p)) && !SourceFiles.Linked(p))
            .Select(p => Path.GetFileName(p)).Order(StringComparer.OrdinalIgnoreCase) : [];

    public void ValidateProjects(ChatProjects selection)
    {
        if (selection.Projects == null || selection.Create && selection.Projects.Length == 0)
            throw new ArgumentException("Choose a project to create.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in selection.Projects)
        {
            var path = Project(name);
            if (!seen.Add(name.Normalize())) throw new ArgumentException("Choose each project only once.");
            bool create = selection.Create && name == selection.Projects[0];
            if (Directory.Exists(path) == create)
                throw new InvalidOperationException(create ? "Folder already exists. Select the existing project." : $"Project '{name}' is missing. Remove it from this chat.");
        }
    }

    internal const int MaxInstructionLength = 800;

    // Reconcile only fresh model output. Reviews must still validate the exact checkpoint
    // and reject a file that appeared or disappeared after planning.
    internal static CodingPlan PreparePlan(string root, CodingPlan plan, CodingRequest input)
    {
        ValidatePlanShape(plan);
        var groups = plan.Files.GroupBy(f => f.Path, StringComparer.Ordinal).ToArray();
        var files = new List<FileTask>(groups.Length);
        foreach (var group in groups)
        {
            var relative = group.Key;
            input.Target(relative);
            var path = SourceFiles.Resolve(root, relative);
            var delete = group.Any(f => f.Operation == "delete");
            if (delete && group.Any(f => f.Operation != "delete"))
                throw new ArgumentException($"Conflicting operations for {relative}. Choose either delete or a single write.");

            // An existing file always goes through the Coder's exact-match patch path.
            var operation = delete ? "delete" : File.Exists(path) ? "edit" : "create";
            if (operation == "create" && group.Any(f => f.Operation == "edit") && !group.Any(f => f.Operation == "create"))
                throw new ArgumentException($"{relative} does not exist. Check the path or use create for a new file.");
            var instruction = string.Join("\n", group.Select(f => f.Instruction?.Trim())
                .Where(s => !string.IsNullOrEmpty(s)).Distinct(StringComparer.Ordinal));
            if (instruction.Length == 0 && !delete && groups.Length == 1)
                instruction = input.Goal.Trim();
            files.Add(new(relative, instruction, operation));
        }
        var prepared = plan with { Files = files.ToArray() };
        ValidatePlan(root, prepared, input);
        return prepared;
    }

    private static void ValidatePlanShape(CodingPlan plan)
    {
        if (string.IsNullOrWhiteSpace(plan.Summary) || plan.Summary.Length > 1500 || plan.Files is not { Length: >= 1 and <= 12 })
            throw new ArgumentException("Plan must include a summary and 1–12 files.");
        for (var i = 0; i < plan.Files.Length; i++)
        {
            var file = plan.Files[i];
            if (file == null || string.IsNullOrWhiteSpace(file.Path))
                throw new ArgumentException($"Plan entry {i + 1} needs a relative source file path.");
            if (file.Operation is not (null or "create" or "edit" or "delete"))
                throw new ArgumentException("Choose create, edit or delete for " + file.Path);
        }
    }

    public static void ValidatePlan(string root, CodingPlan plan, CodingRequest? input = null)
    {
        ValidatePlanShape(plan);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in plan.Files)
        {
            if (string.IsNullOrWhiteSpace(file.Instruction))
                throw new ArgumentException($"Missing instruction for {file.Path}. Describe the change in one sentence.");
            if (file.Instruction.Length > MaxInstructionLength)
                throw new ArgumentException($"Shorten the combined instruction for {file.Path} to {MaxInstructionLength} characters or fewer. Omit code snippets.");
            if (!seen.Add(file.Path.Normalize()))
                throw new ArgumentException($"Duplicate path {file.Path}. Use the exact same spelling and casing for all edits to one file.");
            input?.Target(file.Path);
            var path = SourceFiles.Resolve(root, file.Path);
            // Older checkpoints have no operation. Only an explicit delete can remove a file.
            if (file.Operation == "create" && File.Exists(path))
                throw new ArgumentException(file.Path + " exists. Use edit to modify it.");
            if (file.Operation is "edit" or "delete" && !File.Exists(path))
                throw new ArgumentException(file.Path + " does not exist. Check the path or use create for a new file.");
        }
        if (input is { Multi: true, Create: true } && !plan.Files.Any(f => input.Target(f.Path) == input.Project))
            throw new ArgumentException("Include files for the new project.");
    }

    public static string? Original(string root, string relative)
    {
        var path = SourceFiles.Resolve(root, relative);
        if (Directory.Exists(path)) throw new ArgumentException("A directory occupies the file path.");
        return File.Exists(path) ? SourceFiles.Read(path) : null;
    }

    public static string Render(string? original, Edit[] edits) => Render(original, edits, out _);

    public static string Render(string? original, Edit[] edits, out UndoRange[] undo)
    {
        undo = [];
        if (edits is not { Length: >= 1 and <= 12 } || edits.Any(e => e?.Search == null || e.Replace == null || e.Replace.Contains('\0')))
            throw new ArgumentException("Provide 1–12 text edits.");
        if (original == null)
        {
            if (edits.Length != 1 || edits[0].Search != "" || string.IsNullOrWhiteSpace(edits[0].Replace))
                throw new ArgumentException("New files require exactly one empty search with complete content.");
            return edits[0].Replace;
        }
        var newline = original.Contains("\r\n") ? "\r\n" : "\n";
        var replacements = new List<(int Start, int Length, string Value)>();
        foreach (var edit in edits)
        {
            string search = edit.Search.ReplaceLineEndings(newline);
            int pos = original.IndexOf(search, StringComparison.Ordinal);
            if (string.IsNullOrWhiteSpace(search) || pos < 0 || original.LastIndexOf(search, StringComparison.Ordinal) != pos)
                throw new ArgumentException("Each search must match exactly once. Copy a unique block from the source.");
            replacements.Add((pos, search.Length, edit.Replace.ReplaceLineEndings(newline)));
        }
        var builder = new StringBuilder(original.Length);
        int cursor = 0;
        var ranges = new List<UndoRange>(replacements.Count);
        foreach (var (pos, length, value) in replacements.OrderBy(e => e.Start))
        {
            if (pos < cursor) throw new ArgumentException("Search blocks overlap.");
            builder.Append(original, cursor, pos - cursor);
            ranges.Add(new(builder.Length, value.Length, original.Substring(pos, length)));
            builder.Append(value);
            cursor = pos + length;
        }
        builder.Append(original, cursor, original.Length - cursor);
        var result = builder.ToString();
        if (original == result || string.IsNullOrWhiteSpace(result)) throw new ArgumentException("The patch is empty.");
        undo = ranges.ToArray();
        return result;
    }

    public static string Check(string path, string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > SourceFiles.MaxBytes) throw new ArgumentException("Source too large.");
        var clean = text.TrimStart('\uFEFF');
        switch (Path.GetExtension(path).ToLowerInvariant())
        {
            case ".cs":
                var error = CSharpSyntaxTree.ParseText(clean, new CSharpParseOptions(LanguageVersion.Preview))
                    .GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
                if (error != null) throw new ArgumentException(error.ToString());
                return "C# syntax";
            case ".json":
                using (JsonDocument.Parse(clean, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip })) { }
                return "JSON syntax";
            case ".csproj": case ".xml": case ".slnx":
                using (var xml = System.Xml.XmlReader.Create(new StringReader(clean), new System.Xml.XmlReaderSettings
                {
                    DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null,
                    MaxCharactersInDocument = SourceFiles.MaxBytes
                }))
                    while (xml.Read()) { }
                return "XML syntax";
            default: return "Text and patch checks only";
        }
    }

    // Validate the whole batch before writing. Rename sibling temp files and compensate on an I/O failure.
    public static void Apply(string root, CodingState state, bool revert = false, Action<string>? writtenFile = null)
    {
        var primary = root;
        if (state.Input.Multi) root = Path.GetDirectoryName(root)!;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var batch = state.Changes.Select(change =>
        {
            if (!paths.Add(change.Path.Normalize())) throw new IOException("A file occurs twice in this change set.");
            var target = state.Input.Target(change.Path);
            if (state.Input.Multi && target != state.Input.Project && !Directory.Exists(Path.Combine(root, target)))
                throw new IOException($"Project '{target}' was removed.");
            var before = Original(root, change.Path);
            if (change.Delete)
            {
                if (change.Hash == null || change.ResultHash != null || change.Edits is not [{ Replace: "" }] ||
                    SourceFiles.Hash(change.Edits[0].Search) != change.Hash)
                    throw new IOException("Invalid deletion snapshot.");
                if (revert && before != null)
                    throw new IOException($"{change.Path} was recreated since merge. No files reverted.");
                if (!revert && (before == null || SourceFiles.Hash(before) != change.Hash))
                    throw new IOException($"{change.Path} changed since review. Start a fresh run.");
                return (change.Path, Before: before, After: revert ? change.Edits[0].Search : null, change.Mode);
            }
            if (revert)
            {
                if (before == null || SourceFiles.Hash(before) != change.ResultHash || change.Undo == null)
                    throw new IOException($"{change.Path} changed since merge. No files reverted.");
                string? restored = null;
                if (change.Hash != null)
                {
                    restored = before;
                    foreach (var range in change.Undo.Reverse())
                        restored = restored.Remove(range.Offset, range.Length).Insert(range.Offset, range.Original);
                    if (SourceFiles.Hash(restored) != change.Hash) throw new IOException("Could not restore original content.");
                }
                return (change.Path, Before: (string?)before, After: restored, change.Mode);
            }
            if ((before == null ? null : SourceFiles.Hash(before)) != change.Hash)
                throw new IOException($"{change.Path} changed since review. Start a fresh run.");
            var after = Render(before, change.Edits, out var undo);
            if (SourceFiles.Hash(after) != change.ResultHash || change.Undo == null || !undo.SequenceEqual(change.Undo))
                throw new IOException($"The reviewed content or rollback data for {change.Path} no longer matches.");
            return (change.Path, Before: before, After: (string?)after, change.Mode);
        }).ToArray();
        if (!revert && state.Input.Create && Directory.Exists(primary)) throw new IOException("Project already exists.");
        if (!state.Input.Create && !Directory.Exists(primary)) throw new IOException("Project was removed.");
        var created = new Stack<string>();
        var written = new Stack<(string Path, string? Before, string? After, UnixFileMode? Mode)>();
        try
        {
            foreach (var item in batch)
            {
                Write(item.Path, item.Before, item.After, item.Mode);
                written.Push(item);
                writtenFile?.Invoke(item.Path);
            }
        }
        catch (Exception failure)
        {
            // An external editor may have changed one already-written file. Preserve
            // it and still compensate every other safe file in the batch.
            var conflicts = new List<string>();
            while (written.TryPop(out var item))
            {
                try { Write(item.Path, item.After, item.Before, item.Mode); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                { conflicts.Add(item.Path); }
            }
            while (created.TryPop(out var directory))
            {
                try { if (!SourceFiles.Linked(directory)) Directory.Delete(directory, recursive: false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            if (conflicts.Count != 0)
                throw new IOException("Rollback incomplete. Review these files before retrying. " + string.Join(", ", conflicts), failure);
            throw;
        }

        void Write(string relative, string? expected, string? value, UnixFileMode? mode)
        {
            var path = SourceFiles.Resolve(root, relative);
            if (Original(root, relative) != expected) throw new IOException($"Concurrent change to {relative}.");
            if (value == null) { File.Delete(path); return; }
            var parent = Path.GetDirectoryName(path)!;
            if (!Directory.Exists(parent))
            {
                var missing = new Stack<string>();
                for (var dir = parent; dir != null && !Directory.Exists(dir); dir = Path.GetDirectoryName(dir))
                    missing.Push(dir);
                Directory.CreateDirectory(parent);
                foreach (var dir in missing) created.Push(dir);
            }
            path = SourceFiles.Resolve(root, relative);
            var temp = Path.Combine(parent, "." + Guid.NewGuid().ToString("N") + ".tmp");
            var owned = false;
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    owned = true;
                    file.Write(Encoding.UTF8.GetBytes(value));
                }
                if (expected != null && !OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
                if (mode != null && !OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, mode.Value);
                if (Original(root, relative) != expected) throw new IOException($"Concurrent change to {relative}.");
                File.Move(temp, path, expected != null);
                owned = false;
            }
            finally { if (owned) File.Delete(temp); }
        }
    }
}
