using System.IO.Compression;
using System.Text.Json;

namespace AgctorSDK.CodeGraph.Workspace;

public sealed partial class SourceIndex
{
    private readonly string? _directory;

    public SourceIndex() { }
    public SourceIndex(string directory) => _directory = Path.GetFullPath(directory);

    // The version covers both the tokenizer and the serialized shape. Never persist excerpts or queries.
    private string CachePath(string root) => Path.Combine(_directory!, SourceFiles.Hash(root) + ".v2.br");

    // OrdinalIgnoreCase.GetHashCode is randomized per process. Vector tokens are ASCII.
    private static int TermId(string token)
    {
        uint id = 2166136261;
        foreach (var c in token) id = unchecked((id ^ char.ToUpperInvariant(c)) * 16777619);
        return (int)id;
    }

    private static bool CacheError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or InvalidOperationException;

    private Workspace? Load(string root)
    {
        if (_directory == null) return null;
        try
        {
            var path = CachePath(root);
            if (!File.Exists(path) || SourceFiles.Linked(_directory) || SourceFiles.Linked(path)) return null;
            using var file = File.OpenRead(path);
            using var stream = new BrotliStream(file, CompressionMode.Decompress);
            var saved = JsonSerializer.Deserialize<Workspace>(stream);
            if (saved?.Root != root || saved.Documents is not { Count: <= MaxFiles }) return null;
            long size = 0;
            foreach (var doc in saved.Documents.Values)
            {
                if (doc?.Chunks == null || doc.Defines == null || doc.References == null || doc.Hash == null ||
                    doc.Members == null || doc.Members.Contains(null) ||
                    doc.Defines.Contains(null) || doc.References.Contains(null)) return null;
                int offset = 0;
                foreach (var chunk in doc.Chunks)
                {
                    if (chunk?.Terms == null || chunk.Start != offset || chunk.Length is < 1 or > 1800 ||
                        chunk.Line < 1 || (offset += chunk.Length) > SourceFiles.MaxBytes) return null;
                }
                size += offset;
            }
            return size == saved.Characters && size <= MaxCharacters ? saved : null;
        }
        catch (Exception ex) when (CacheError(ex)) { return null; }
    }

    private bool Save(Workspace workspace, CancellationToken ct)
    {
        if (_directory == null) return false;
        var path = CachePath(workspace.Root);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(_directory);
            if (SourceFiles.Linked(_directory)) return false;
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temp, options))
            using (var stream = new BrotliStream(file, CompressionLevel.Fastest))
                JsonSerializer.Serialize(stream, workspace);
            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, true);
            return true;
        }
        catch (Exception ex) when (CacheError(ex)) { return false; }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (CacheError(ex)) { }
        }
    }
}
