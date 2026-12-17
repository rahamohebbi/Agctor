using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.Text;

namespace AgctorSDK.Host.Services.Sandboxes;

public sealed class MicrosandboxProvider(IConfiguration configuration) : LocalSandboxProvider(configuration)
{
    public override string Id => "microsandbox";
    public override string Name => "Microsandbox";
    public override string Description => "Local Linux microVM · Requires msb and hardware virtualization";
    protected override string Binary => "msb";
    protected override string[] Launch(SandboxSettings s, string name, string empty) =>
    [
        "--local", "run", "--name", name, "--pull", "never", "--no-net", "--no-tty",
        "--timeout", $"{s.TimeoutSeconds}s",
        "--cpus", $"{s.Cpus}", "--memory", $"{s.MemoryMiB}M", "--root-disk", "tmpfs:1G",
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
    protected abstract string Binary { get; }
    protected abstract string[] Launch(SandboxSettings settings, string name, string empty);
    protected abstract string[] Remove(string name, string empty);

    private string Executable()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configured = configuration[$"Agctor:Sandbox:Executables:{Id}"];
        string[] folders = ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin",
            Path.Combine(home, ".local", "bin"), Path.Combine(home, ".microsandbox", "bin"), Path.Combine(home, ".msb", "bin")];
        var path = configured ?? folders.Select(dir => Path.Combine(dir, Binary)).FirstOrDefault(File.Exists);
        if (path == null || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new InvalidOperationException($"Install {Binary} or configure Agctor:Sandbox:Executables:{Id} with its absolute path. Host execution is blocked.");
        return path;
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
                result = await Communicate(process, job.Files, ct);
                return result;
            }
            finally
            {
                // A cancelled CLI may leave a detached VM. Cleanup uses its own deadline.
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var remove = Start(executable, empty.FullName, Remove(name, empty.FullName));
                var removed = await Communicate(remove, null, cleanup.Token);
                if (removed.Code != 0)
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

    private static Process Start(string executable, string directory, IEnumerable<string> args)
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
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Process.Start(info) ?? throw new InvalidOperationException("Could not launch sandbox.");
    }

    private static async Task<SandboxResult> Communicate(Process process, IReadOnlyDictionary<string, string>? files, CancellationToken ct)
    {
        using var stop = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
        });
        var stdout = Tail(process.StandardOutput, ct);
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
        return new(process.ExitCode, (await stdout + "\n" + await stderr).Trim());
    }

    private static async Task<string> Tail(StreamReader reader, CancellationToken ct)
    {
        var tail = new StringBuilder();
        var buffer = new char[2048];
        int count;
        while ((count = await reader.ReadAsync(buffer, ct)) > 0)
        {
            tail.Append(buffer, 0, count);
            if (tail.Length > 6000) tail.Remove(0, tail.Length - 6000);
        }
        return tail.ToString();
    }
}
