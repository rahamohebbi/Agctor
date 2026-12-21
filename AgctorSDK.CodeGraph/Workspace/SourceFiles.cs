using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgctorSDK.CodeGraph.Workspace;

internal sealed class SourceChangedException : IOException
{
    public SourceChangedException() : base("Source is still changing. Retry after saving the files.") { }
}

/// <summary>The scanner, prompt reader and edit tool share the same path and text policy.</summary>
public static class SourceFiles
{
    public const int MaxBytes = 256 * 1024;
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "bin", "obj", "node_modules", "dist", "build", "target", "vendor", "coverage", "out",
        "artifacts", "venv", "__pycache__", "packages", "generated", "wwwroot/lib", "secrets",
        "package-lock.json", "yarn.lock", "pnpm-lock.yaml", "appsettings.User.json"
    };
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".csproj", ".sln", ".slnx", ".props", ".targets", ".razor", ".cshtml", ".fs", ".vb",
        ".js", ".ts", ".jsx", ".tsx", ".mjs", ".cjs", ".vue", ".svelte", ".html", ".css", ".scss",
        ".py", ".go", ".rs", ".java", ".kt", ".swift", ".dart", ".php", ".rb", ".cpp", ".c", ".h",
        ".hpp", ".sql", ".md", ".txt", ".json", ".xml", ".toml", ".yaml", ".yml", ".sh", ".ps1"
    };
    public static bool Allowed(string part) =>
        part.Length is > 0 and <= 160 && part[0] != '.' && !part.EndsWith('.') && part == part.Trim() &&
        !part.Any(char.IsControl) && part.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) < 0 &&
        !Skip.Contains(part) && !Regex.IsMatch(part, @"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase);

    public static bool Source(string name) => Allowed(name) &&
        (Extensions.Contains(Path.GetExtension(name)) || name is "Dockerfile" or "Makefile" or "go.mod") &&
        !Regex.IsMatch(name, @"(secret|credential|private[-_]?key|\.local\.(json|ya?ml|xml|toml)$|(?:^|[._-])(?:tokens?|passwords?|api[-_]?key)\.(?:txt|json|ya?ml|toml)$|\.min\.|\.g\.cs$|\.user\.|^appsettings\.(local|production))", RegexOptions.IgnoreCase);

    public static bool Linked(string path) => new FileInfo(path).LinkTarget != null ||
        ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));

    // A .NET Tools/Build namespace can contain handwritten build helpers.
    // Keep generated build trees, nested output and non-C# assets excluded.
    private static bool BuildSource(string[] parts) =>
        parts is [.., "Tools", "Build", var file] && file.EndsWith(".cs", StringComparison.Ordinal) &&
        parts.Take(parts.Length - 2).All(Allowed);

    public static string Resolve(string root, string relative)
    {
        var parts = relative.Split('/');
        if (parts.Length > 32 || (!parts.All(Allowed) && !BuildSource(parts)) || !Source(parts[^1]) || Linked(root))
            throw new ArgumentException("Use a supported relative source path inside the project.");
        var path = root;
        foreach (var part in parts)
        {
            path = Path.Combine(path, part);
            if (Linked(path)) throw new ArgumentException("Linked files and directories are excluded.");
        }
        return path;
    }

    public static IEnumerable<string> Enumerate(string root, CancellationToken ct)
    {
        if (Linked(root)) throw new ArgumentException("Choose a project without symbolic links.");
        if (!Directory.Exists(root)) yield break;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                bool build = name == "Build" && Path.GetFileName(directory) == "Tools" && directory != root;
                if ((!Allowed(name) && !build) || Linked(path)) continue;
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.Count(c => c == '/') >= 32) continue;
                if (directory != root && Path.GetFileName(directory) == "Build" &&
                    (!BuildSource(relative.Split('/')) || Directory.Exists(path))) continue;
                if (Directory.Exists(path))
                {
                    if (!relative.EndsWith("wwwroot/lib", StringComparison.OrdinalIgnoreCase)) pending.Push(path);
                }
                else if (Source(name) && new FileInfo(path).Length <= MaxBytes) yield return relative;
            }
        }
    }

    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    public static string Read(string path) => ReadFile(path, false, null).Text!;

    internal static (string Hash, string? Text) ReadIndexed(string path, string? knownHash) =>
        ReadFile(path, true, knownHash);

    private static (string Hash, string? Text) ReadFile(string path, bool indexed, string? knownHash)
    {
        using var file = File.OpenRead(path);
        var size = file.Length;
        if (size > MaxBytes) throw new InvalidDataException("File exceeds the source size limit.");
        var buffer = ArrayPool<byte>.Shared.Rent((int)size);
        try
        {
            var bytes = buffer.AsSpan(0, (int)size);
            try { file.ReadExactly(bytes); }
            catch (EndOfStreamException) { throw new SourceChangedException(); }
            if (file.Length != size) throw new SourceChangedException();
            if (bytes.Contains((byte)0)) throw new InvalidDataException("Binary file.");
            var hash = indexed ? Convert.ToHexString(SHA256.HashData(bytes)) : "";
            return (hash, hash == knownHash ? null : Utf8.GetString(bytes));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
