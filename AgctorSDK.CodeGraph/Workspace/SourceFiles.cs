using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgctorSDK.CodeGraph.Workspace;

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
        !Regex.IsMatch(name, @"(secret|credential|private[-_]?key|\.min\.|\.g\.cs$|\.user\.|^appsettings\.(local|production))", RegexOptions.IgnoreCase);

    public static bool Linked(string path) => new FileInfo(path).LinkTarget != null ||
        ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint));

    public static string Resolve(string root, string relative)
    {
        var parts = relative.Split('/');
        if (parts.Length > 32 || !parts.All(Allowed) || !Source(parts[^1]) || Linked(root))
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
                if (!Allowed(name) || Linked(path)) continue;
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                if (relative.Count(c => c == '/') >= 32) continue;
                if (Directory.Exists(path))
                {
                    if (!relative.EndsWith("wwwroot/lib", StringComparison.OrdinalIgnoreCase)) pending.Push(path);
                }
                else if (Source(name) && new FileInfo(path).Length <= MaxBytes) yield return relative;
            }
        }
    }

    public static string Read(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length > MaxBytes) throw new InvalidDataException("File exceeds the source size limit.");
        var data = new byte[(int)file.Length];
        file.ReadExactly(data);
        if (data.Contains((byte)0)) throw new InvalidDataException("Binary file.");
        return new UTF8Encoding(false, true).GetString(data);
    }

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
