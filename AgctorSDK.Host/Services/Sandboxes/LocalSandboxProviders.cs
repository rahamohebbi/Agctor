using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.Text;

namespace AgctorSDK.Host.Services.Sandboxes;

public sealed class MicrosandboxProvider(IConfiguration configuration) : LocalSandboxProvider(configuration)
{
    public override string Id => "microsandbox";
    public override string Name => "Microsandbox";
    public override string Description => "Local Linux microVM · Hardware virtualization required";
    protected override string Binary => OperatingSystem.IsWindows() ? "msb.exe" : "msb";
    public override IReadOnlyList<SandboxToolchain> Toolchains => MicrosandboxSetup.Presets;
    // Keep the root short enough for macOS Unix-domain sockets.
    internal string ManagedHome { get; } = Path.Combine(configuration["Agctor:Sandbox:RuntimeRoot"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agctor"),
        "msb-" + MicrosandboxInstaller.Version);
    internal string ManagedCli => Path.Combine(ManagedHome, "bin", Binary);
    internal bool HasOverride => ConfiguredPath != null;
    protected override string? ManagedPath => ManagedCli;
    protected override void Configure(ProcessStartInfo info)
    {
        if (info.FileName == ManagedCli)
        {
            // Use the same anonymous registry context for preparation and offline jobs.
            info.Environment["MSB_HOME"] = info.Environment["HOME"] = ManagedHome;
            if (OperatingSystem.IsWindows()) info.Environment["USERPROFILE"] = ManagedHome;
        }
        // Only the curated registry download may use the host HTTPS proxy.
        // Never pass proxy settings to an agent job or the guest.
        if (info.ArgumentList is ["image", "pull", "--quiet", _])
        {
            foreach (var key in new[] { "HTTPS_PROXY", "https_proxy", "NO_PROXY", "no_proxy" })
                if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value) info.Environment[key] = value;
        }
    }

    internal async Task<SandboxResult> InspectAsync(string[] args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var empty = Directory.CreateTempSubdirectory("agctor-msb-");
        try
        {
            using var process = Start(Executable(), empty.FullName, args);
            return await Communicate(process, null, ct);
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException("Microsandbox could not start. Check executable permissions and system compatibility.");
        }
        finally { empty.Delete(true); }
    }

    protected override string[] Launch(SandboxSettings s, string name, string empty) =>
    [
        "--local", "run", "--name", name, "--pull", "never", "--no-net", "--no-tty",
        "--timeout", $"{s.TimeoutSeconds}s",
        "--cpus", $"{s.Cpus}", "--memory", $"{s.MemoryMiB}M", "--root-disk", $"tmpfs:{Math.Min(1024, s.MemoryMiB)}M",
        "--user", "65534:65534", "--workdir", "/tmp", "--entrypoint", "/bin/sh", s.Image, "--"
    ];
    protected override string[] Remove(string name, string empty) => ["--local", "rm", "--force", name];
}

public sealed class DockerSandboxProvider(IConfiguration configuration) : LocalSandboxProvider(configuration)
{
    public override string Id => "docker";
    public override string Name => "Docker";
    public override string Description => "Local Linux container · Shares the Docker host kernel. Use only for trusted projects.";
    protected override string Binary => "docker";
    // Ignore contexts, proxy injection from user config, and remote DOCKER_HOST.
    private static string[] Local(string empty) => ["--config", empty, "--host", OperatingSystem.IsWindows()
        ? "npipe:////./pipe/docker_engine" : "unix:///var/run/docker.sock"];
    protected override string[] Launch(SandboxSettings s, string name, string empty) =>
    [
        .. Local(empty), "run", "--name", name, "--interactive", "--pull=never", "--network=none",
        "--read-only", "--tmpfs", "/tmp:rw,nosuid,nodev,size=1g,mode=1777", "--cap-drop=ALL",
        "--security-opt=no-new-privileges", "--pids-limit=256", "--log-driver=none",
        "--cpus", $"{s.Cpus}", "--memory", $"{s.MemoryMiB}m", "--memory-swap", $"{s.MemoryMiB}m",
        "--user", "65534:65534", "--workdir", "/tmp", "--entrypoint", "/bin/sh", s.Image
    ];
    protected override string[] Remove(string name, string empty) => [.. Local(empty), "rm", "--force", "--volumes", name];
}

// One guest per approval. Batch all suite commands and stream files once over stdin.
// No project path is ever mounted or used as a host process working directory.
public abstract class LocalSandboxProvider(IConfiguration configuration) : ISandboxProvider
{
    public abstract string Id { get; }
    public abstract string Name { get; }
    public abstract string Description { get; }
    public virtual IReadOnlyList<SandboxToolchain> Toolchains => [];
    protected abstract string Binary { get; }
    protected abstract string[] Launch(SandboxSettings settings, string name, string empty);
    protected abstract string[] Remove(string name, string empty);

    protected string? ConfiguredPath => configuration[$"Agctor:Sandbox:Executables:{Id}"];
    protected virtual string? ManagedPath => null;
    protected virtual void Configure(ProcessStartInfo info) { }

    internal string? FindExecutable()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configured = ConfiguredPath;
        string[] folders = ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin",
            Path.Combine(home, ".local", "bin"), Path.Combine(home, ".microsandbox", "bin"), Path.Combine(home, ".msb", "bin")];
        var path = configured ?? (File.Exists(ManagedPath) ? ManagedPath : null) ?? folders.Select(dir => Path.Combine(dir, Binary)).FirstOrDefault(File.Exists);
        return path != null && Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
    }

    protected string Executable()
    {
        return FindExecutable() ?? throw new InvalidOperationException($"Install {Binary} or configure Agctor:Sandbox:Executables:{Id} with its absolute path. Host execution is blocked.");
    }

    public async Task<SandboxResult> RunAsync(SandboxSettings settings, SandboxJob job, CancellationToken ct)
    {
        var executable = Executable();
        var name = "agctor-" + Guid.NewGuid().ToString("N");
        var empty = Directory.CreateTempSubdirectory("agctor-run-");
        try
        {
            // Guest sh receives command arguments as positional parameters. No paths or model
            // output are interpolated into the script. Each command gets EOF rather than the archive.
            var script = new StringBuilder("""
                set -eu
                umask 077
                export CI=true HOME=/tmp/agctor-home DOTNET_CLI_TELEMETRY_OPTOUT=1
                mkdir "$HOME" /tmp/agctor-work
                cd /tmp/agctor-work
                tar -xf -
                exec </dev/null

                """);
            var args = Launch(settings, name, empty.FullName).ToList();
            foreach (var parts in job.Commands)
            {
                script.AppendLine(string.Join(' ', Enumerable.Range(1, parts.Length).Select(i => "\"${" + i + "}\"")));
                script.AppendLine($"shift {parts.Length}");
            }
            args.AddRange(["-c", script.ToString(), "agctor"]);
            args.AddRange(job.Commands.SelectMany(parts => parts));
            ct.ThrowIfCancellationRequested();
            using var process = Start(executable, empty.FullName, args);
            SandboxResult? result = null;
            try
            {
                result = await Communicate(process, job.Files, ct, job.Browser != null);
                return result;
            }
            finally
            {
                // A cancelled CLI may leave a detached VM. Cleanup uses its own deadline.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var remove = Start(executable, empty.FullName, Remove(name, empty.FullName));
                var removed = await Communicate(remove, null, cleanup.Token);
                if (removed.Code != 0 && !(Id == "microsandbox" && result is { Code: not 0 } &&
                    removed.Output.Contains("sandbox not found: " + name, StringComparison.Ordinal)))
                {
                    // A failed launch can also mean there was no instance to remove.
                    var notice = $"Could not confirm removal of {Name} sandbox {name}. Check the local runtime.";
                    if (result == null || result.Code == 0) throw new InvalidOperationException(notice);
                    throw new InvalidOperationException($"{notice} {result.Output[^Math.Min(400, result.Output.Length)..]}");
                }
            }
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException($"Could not launch {Name}. Check its installation and permissions.");
        }
        finally { empty.Delete(true); }
    }

    protected Process Start(string executable, string directory, IEnumerable<string> args)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment.Clear();
        if (OperatingSystem.IsWindows()) info.Environment["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot");
        info.Environment["HOME"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        info.Environment["PATH"] = OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/usr/bin:/bin:/usr/local/bin:/opt/homebrew/bin";
        if (OperatingSystem.IsWindows()) info.Environment["USERPROFILE"] = info.Environment["HOME"];
        foreach (var arg in args) info.ArgumentList.Add(arg);
        Configure(info);
        return Process.Start(info) ?? throw new InvalidOperationException("Could not launch sandbox.");
    }

    protected static async Task<SandboxResult> Communicate(Process process, IReadOnlyDictionary<string, string>? files, CancellationToken ct, bool screenshot = false)
    {
        using var stop = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
        });
        var stdout = Tail(process.StandardOutput, ct, screenshot ? VisualBrowser.OutputLimit + 1 : 6000);
        var stderr = Tail(process.StandardError, ct);
        IOException? inputError = null;
        try
        {
            await using var input = process.StandardInput.BaseStream;
            if (files != null)
            {
                await using var writer = new TarWriter(input, TarEntryFormat.Pax, leaveOpen: true);
                foreach (var (path, text) in files)
                {
                    using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(text));
                    var entry = new PaxTarEntry(TarEntryType.RegularFile, path)
                    {
                        DataStream = bytes, Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite, Uid = 65534, Gid = 65534
                    };
                    await writer.WriteEntryAsync(entry, ct);
                }
            }
        }
        catch (IOException ex) { inputError = ex; } // Surface CLI errors such as a missing local image.
        await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(ct));
        ct.ThrowIfCancellationRequested();
        if (inputError != null && process.ExitCode == 0) throw new IOException("Sandbox input was interrupted.", inputError);
        if (screenshot) return VisualBrowser.Decode(process.ExitCode, await stdout);
        return new(process.ExitCode, (await stdout + "\n" + await stderr).Trim());
    }

    private static async Task<string> Tail(StreamReader reader, CancellationToken ct, int limit = 6000)
    {
        var tail = new StringBuilder();
        var buffer = new char[2048];
        int count;
        while ((count = await reader.ReadAsync(buffer, ct)) > 0)
        {
            tail.Append(buffer, 0, count);
            if (tail.Length > limit) tail.Remove(0, tail.Length - limit);
        }
        return tail.ToString();
    }
}
