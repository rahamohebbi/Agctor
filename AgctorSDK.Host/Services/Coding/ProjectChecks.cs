using System.Diagnostics;
using System.Text.Json;
using AgctorSDK.CodeGraph.Workspace;
using System.Text;

namespace AgctorSDK.Host.Services.Coding;

internal static class ProjectChecks
{
    public static string? Detect(string root)
    {
        bool Has(string pattern) => Directory.EnumerateFiles(root, pattern).Any();
        if (Has("*.sln") || Has("*.slnx") || Has("*.csproj")) return "dotnet test";
        if (Has("package.json") && !OperatingSystem.IsWindows()) return "npm test";
        if (Has("go.mod")) return "go test ./...";
        if (Has("Cargo.toml")) return "cargo test";
        if (Has("*.py") || Has("pyproject.toml")) return "python3 -m unittest discover";
        return null;
    }

    private static IEnumerable<string[]> Commands(string root, string suite, CancellationToken ct)
    {
        if (!Directory.Exists(root)) yield break;
        var all = Detect(root);
        if (suite == "test" && all != null) { yield return all.Split(' '); yield break; }
        if (all == "npm test")
        {
            using var manifest = JsonDocument.Parse(SourceFiles.Read(SourceFiles.Resolve(root, "package.json")));
            if (manifest.RootElement.TryGetProperty("scripts", out var scripts) &&
                scripts.TryGetProperty("test:" + suite, out _)) yield return ["npm", "run", "test:" + suite];
            yield break;
        }
        if (all == "python3 -m unittest discover" || all == null && Directory.Exists(Path.Combine(root, "tests")))
        {
            foreach (var folder in new[] { "tests/" + suite, suite + "_tests" })
            {
                if (!Directory.Exists(Path.Combine(root, folder))) continue;
                SourceFiles.Resolve(root, folder + "/__init__.py");
                yield return ["python3", "-m", "unittest", "discover", "-s", folder];
                yield break;
            }
            if (all == "python3 -m unittest discover" && suite == "unit" &&
                !Directory.Exists(Path.Combine(root, "tests", "integration")) && !Directory.Exists(Path.Combine(root, "integration_tests")))
                yield return ["python3", "-m", "unittest", "discover"];
        }
        if (all == "cargo test")
        {
            if (suite == "unit") yield return ["cargo", "test", "--lib"];
            if (suite == "integration" && Directory.Exists(Path.Combine(root, "tests")))
            {
                foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.rs").Order())
                {
                    SourceFiles.Resolve(root, "tests/" + Path.GetFileName(file));
                    yield return ["cargo", "test", "--test", Path.GetFileNameWithoutExtension(file)];
                }
            }
        }
        if (all is not ("dotnet test" or null)) yield break;
        foreach (var path in SourceFiles.Enumerate(root, ct).Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).Order())
        {
            if (!Path.GetFileName(path).Contains("Test", StringComparison.OrdinalIgnoreCase)) continue;
            bool integration = path.Contains("Integration", StringComparison.OrdinalIgnoreCase);
            if (suite == "test" || (suite == "integration") == integration) yield return ["dotnet", "test", "./" + path];
        }
    }

    private static string Describe(string[] parts) => string.Join(" ", parts.Select(p => p.Contains(' ') ? $"\"{p}\"" : p));

    public static string? SuiteCommand(string root, string suite, CancellationToken ct)
    {
        var commands = Commands(root, suite, ct).Select(Describe).ToArray();
        return commands.Length == 0 ? null : string.Join(" && ", commands);
    }

    public static async Task<(int Code, string Output)> RunSuiteAsync(string root, string suite, string approved, CancellationToken ct)
    {
        var commands = Commands(root, suite, ct).ToArray();
        if (commands.Length == 0 || string.Join(" && ", commands.Select(Describe)) != approved)
            throw new InvalidOperationException("The test command changed after approval.");
        var output = "";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        foreach (var parts in commands)
        {
            var result = await ExecuteAsync(root, parts, limit.Token);
            output += "$ " + Describe(parts) + "\n" + result.Output + "\n";
            if (output.Length > 12000) output = output[^12000..];
            if (result.Code != 0) return (result.Code, output);
        }
        return (0, output);
    }

    public static async Task<(int Code, string Output)> RunAsync(string root, string command, CancellationToken ct)
    {
        if (command != Detect(root)) throw new InvalidOperationException("The test command changed after approval.");
        return await ExecuteAsync(root, command.Split(' '), ct);
    }

    private static async Task<(int Code, string Output)> ExecuteAsync(string root, string[] parts, CancellationToken ct)
    {
        var start = new ProcessStartInfo(parts[0])
        {
            WorkingDirectory = root, UseShellExecute = false, RedirectStandardError = true,
            RedirectStandardOutput = true, RedirectStandardInput = true, CreateNoWindow = true
        };
        foreach (var part in parts.Skip(1)) start.ArgumentList.Add(part);
        start.Environment["CI"] = "true";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the test runner.");
        process.StandardInput.Close();
        try
        {
            var stdout = Tail(process.StandardOutput);
            var stderr = Tail(process.StandardError);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(limit.Token));
            return (process.ExitCode, await stdout + "\n" + await stderr);
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }

        async Task<string> Tail(StreamReader stream)
        {
            var tail = new StringBuilder();
            var buffer = new char[2048];
            while (await stream.ReadAsync(buffer, limit.Token) is int n && n > 0)
            {
                tail.Append(buffer, 0, n);
                if (tail.Length > 6000) tail.Remove(0, tail.Length - 6000);
            }
            return tail.ToString();
        }
    }
}
