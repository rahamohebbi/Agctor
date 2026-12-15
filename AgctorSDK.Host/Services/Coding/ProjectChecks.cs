using System.Diagnostics;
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

    public static async Task<(int Code, string Output)> RunAsync(string root, string command, CancellationToken ct)
    {
        if (command != Detect(root)) throw new InvalidOperationException("The test command changed after approval.");
        var parts = command.Split(' ');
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
