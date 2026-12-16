using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Core.Workflows;

namespace AgctorSDK.Host.Services.Coding;

// One mailbox owns file drafts and approved filesystem operations. A draft is never a partial disk write.
public sealed class CodingFileAgent
{
    public const string Name = "File Editor";
    public static string Mailbox(string phase) => phase is "Code" or "Apply" or "Revert" ? Name : phase;
    private readonly ConcurrentDictionary<(string, long), FileStreamPreview> _active = new();
    internal FileStreamPreview? Preview(string id, long revision) => _active.GetValueOrDefault((id, revision));

    public async Task<Proposal> DraftAsync(AgentRun run, string root, CodingState state,
        Func<FileTask, string?, Action<string>, Task<Patch>> generate)
    {
        var file = state.Plan!.Files[state.Changes.Count];
        state.Input.Target(file.Path);
        var source = CodingWorkspace.Original(root, file.Path);
        if (file.Operation == "create" && source != null || file.Operation is "edit" or "delete" && source == null)
            throw new IOException($"{file.Path} changed since planning. Retry the message.");
        var hash = source == null ? null : SourceFiles.Hash(source);
        if (file.Operation == "delete")
        {
            var path = SourceFiles.Resolve(root, file.Path);
            UnixFileMode? mode = OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(path);
            return new(file.Path, hash, [new(source!, "")], "Delete on merge", null, Delete: true, Mode: mode);
        }

        var key = (run.Id, run.Revision);
        var preview = _active[key] = new(file.Path, source == null ? "create" : "edit");
        try
        {
            var patch = await generate(file, source, preview.Append);
            var text = CodingWorkspace.Render(source, patch.Edits, out var undo);
            return new(file.Path, hash, patch.Edits, CodingWorkspace.Check(file.Path, text), SourceFiles.Hash(text), undo);
        }
        finally { _active.TryRemove(key, out _); }
    }

    public void Write(AgentRun run, string root, CodingState state, bool revert)
    {
        var key = (run.Id, run.Revision);
        var preview = _active[key] = new("", revert ? "revert" : "apply");
        try { CodingWorkspace.Apply(root, state, revert, preview.Written); }
        finally { _active.TryRemove(key, out _); }
    }
}

// A late subscriber can see the current draft. Slow clients skip frames, never delaying the model
// or producing a database event for each token. The normal workflow saves the validated diff.
internal sealed class FileStreamPreview(string path, string operation)
{
    private readonly StringBuilder _buffer = new();
    private int _version;
    private string _path = path;

    public void Append(string chunk)
    {
        lock (_buffer) { _buffer.Append(chunk); _version++; }
    }

    public void Written(string file)
    {
        lock (_buffer) { _path = file; _version++; }
    }

    public object? Snapshot(ref int seen)
    {
        string raw, file;
        lock (_buffer)
        {
            if (_version == seen) return null;
            seen = _version;
            raw = _buffer.ToString();
            file = _path;
        }
        var (field, text) = CurrentField(raw);
        return new { path = file, operation, field, text = text.Length > 4096 ? text[^4096..] : text };
    }

    // Only display literal search/replace values. An incomplete escape waits for the next frame.
    private static (string Field, string Text) CurrentField(string raw)
    {
        var bytes = Encoding.UTF8.GetBytes(raw);
        var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
        string? key = null;
        var last = ("", "");
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.PropertyName)
                    key = reader.GetString();
                else
                {
                    if (key is "search" or "replace" && reader.TokenType == JsonTokenType.String)
                        last = (key, reader.GetString()!);
                    key = null;
                }
            }
            if (key is "search" or "replace")
            {
                var tail = Encoding.UTF8.GetString(bytes.AsSpan((int)reader.BytesConsumed)).TrimStart();
                if (tail.StartsWith('"')) return (key, JsonSerializer.Deserialize<string>(tail + '"')!);
            }
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        return last;
    }
}
