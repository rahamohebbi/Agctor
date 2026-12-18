using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace AgctorSDK.Host.Services.Coding;

// Git runs on the trusted host. No shell, interpolated command lines, model
// arguments, terminal prompts, guest network, or automatic repository discovery.
internal sealed class RepositoryGit(string root, CancellationToken ct)
{
    private static string Executable()
    {
        var name = OperatingSystem.IsWindows() ? "git.exe" : "git";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (!Path.IsPathFullyQualified(dir)) continue;
            var exe = Path.Combine(dir, name);
            if (File.Exists(exe)) return exe;
        }
        throw new InvalidOperationException("Install Git on the AGCTOR host and restart the host.");
    }

    internal async Task<string> Run(params string[] args)
    {
        var start = new ProcessStartInfo(Executable())
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "never";
        start.Environment["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes";
        start.Environment["GIT_ALLOW_PROTOCOL"] = "https:ssh:file";
        start.Environment["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(root);
        start.Environment["LC_ALL"] = "C";
        foreach (var arg in new[] { "--no-pager", "--no-optional-locks", "--literal-pathspecs",
            "-c", "core.fsmonitor=false", "-c", "core.untrackedCache=false", "-c", "submodule.recurse=false",
            "-c", "push.followTags=false", "-c", "color.ui=false", "-c", "gc.auto=0" }.Concat(args))
            start.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = start };
        ct.ThrowIfCancellationRequested();
        try { proc.Start(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        { throw new InvalidOperationException("Could not start Git. Check the installation on the AGCTOR host."); }
        proc.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        using var kill = timeout.Token.Register(() =>
        {
            try { proc.Kill(entireProcessTree: true); } catch (Exception) { }
        });
        try
        {
            var output = Read(proc.StandardOutput, timeout.Token);
            var error = Read(proc.StandardError, timeout.Token);
            await Task.WhenAll(output, error, proc.WaitForExitAsync(timeout.Token));
            if (proc.ExitCode != 0)
            {
                // Remote output can include URL credentials, helper errors or arbitrary control characters.
                var detail = error.Result;
                var reason = detail.Contains("non-fast-forward") || detail.Contains("fetch first") || detail.Contains("fast-forward")
                    ? "The branches diverged or the remote advanced. Fetch and review the history."
                    : detail.Contains("Authentication") || detail.Contains("Permission denied") || detail.Contains("could not read Username")
                    ? "Check the host's saved Git credentials or SSH agent."
                    : detail.Contains("Author identity") ? "Configure the Git author name and email on the host."
                    : detail.Contains("does not appear to be") || detail.Contains("No such remote")
                    ? "Check the configured remote and repository access."
                    : "Check Git status, repository permissions and any local hooks.";
                throw new InvalidOperationException($"Git {args[0]} failed (exit {proc.ExitCode}). {reason}");
            }
            if (output.Result.Length > MaxChars) throw new InvalidOperationException("Git output is too large. Narrow the changes first.");
            return output.Result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Git timed out. Check repository and remote status before retrying.");
        }
    }

    private const int MaxChars = 512 * 1024;
    private static async Task<string> Read(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[4096];
        var result = new StringBuilder();
        while (await reader.ReadAsync(buffer.AsMemory(), token) is var n && n > 0)
            if (result.Length <= MaxChars) result.Append(buffer, 0, n);
        return result.ToString();
    }

    internal async Task Validate()
    {
        // Repository-local configuration must not inject commands into preview or
        // change the worktree, credential source or transport behind the user's back.
        var names = await Run("config", "--local", "--no-includes", "--name-only", "--list");
        if (Regex.IsMatch(names, @"(?im)^(?:include(?:if)?\.|core\.(?:worktree|sshcommand|askpass|gitproxy)|filter\.|credential\.|url\.|protocol\.|gpg\.|remote\..*\.(?:proxy|uploadpack|receivepack|vcs|mirror)|extensions\.(?:worktreeconfig|partialclone)|http\.)"))
            throw new InvalidOperationException("This repository has custom Git execution, transport or worktree settings. Review them before using Git in chat.");
        if ((await Run("rev-parse", "--show-prefix")).Trim() != "")
            throw new InvalidOperationException("Select the repository root as the primary project.");
    }
}
