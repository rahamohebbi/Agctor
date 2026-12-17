namespace AgctorSDK.Host.Services.Sandboxes;

public sealed record MicrosandboxStatus(bool Installed, bool CanInstall, string? Version, string? Issue);

public sealed class MicrosandboxSetup(MicrosandboxProvider provider, MicrosandboxInstaller installer, SandboxService sandbox)
{
    // Only these public images may be downloaded. A custom local image never triggers a pull.
    internal static readonly SandboxToolchain[] Presets =
    [
        new("Python 3.12", "python:3.12-slim", ["python3", "--version"]),
        new(".NET 10 SDK", "mcr.microsoft.com/dotnet/sdk:10.0", ["dotnet", "--version"]),
        new("Node.js 24", "node:24-bookworm-slim", ["npm", "--version"]),
        new("Visual UI · Chromium + Node", VisualBrowser.ImageName, ["node", "--version"]),
        new("Go 1.25", "golang:1.25-bookworm", ["/usr/local/go/bin/go", "version"]),
        new("Rust", "rust:1-slim-bookworm", ["cargo", "--version"])
    ];

    internal Task<MicrosandboxStatus> StatusAsync(bool install, CancellationToken ct) =>
        sandbox.ExclusiveAsync(() => StatusInSlotAsync(install, ct), ct);

    internal Task<MicrosandboxStatus> StatusInSlotAsync(bool install, CancellationToken ct) =>
        RunAsync(install ? 300 : 20, async token =>
        {
            if (provider.FindExecutable() == null)
            {
                if (provider.HasOverride)
                    return new MicrosandboxStatus(false, false, null, "The configured Microsandbox executable is missing. Correct the host override first.");
                if (MicrosandboxInstaller.Current == null)
                    return new MicrosandboxStatus(false, false, null, "Automatic setup supports Apple silicon and x64 or ARM64 Linux and Windows.");
                if (!install) return new MicrosandboxStatus(false, true, null, null);
                await installer.InstallAsync(token);
            }
            var version = await provider.InspectAsync(["--version"], token);
            if (version.Code != 0 || !version.Output.StartsWith("msb ", StringComparison.Ordinal))
                return new MicrosandboxStatus(true, false, null, "Cannot identify the installed msb CLI. Check its installation.");
            var doctor = await provider.InspectAsync(["doctor"], token);
            return new MicrosandboxStatus(true, false, version.Output.Split('\n')[0], doctor.Code == 0 ? null : HostIssue(doctor.Output));
        }, ct);

    private static string HostIssue(string output)
    {
        if (output.Contains("libkrunfw", StringComparison.OrdinalIgnoreCase) &&
            output.Contains("not found", StringComparison.OrdinalIgnoreCase))
            return "Microsandbox firmware is missing. Repair the existing runtime installation.";
        if (OperatingSystem.IsLinux()) return "Host check failed. Verify hardware virtualization and read/write access to /dev/kvm for AGCTOR.";
        if (OperatingSystem.IsWindows()) return "Host check failed. Enable Windows Hypervisor Platform and hardware virtualization, then restart Windows.";
        return "Host check failed. Verify Apple silicon, Hypervisor.framework access and the Microsandbox installation.";
    }

    internal Task<bool> PrepareAsync(string image, CancellationToken ct) =>
        sandbox.ExclusiveAsync(() => PrepareInSlotAsync(image, ct), ct);

    internal Task<bool> PrepareInSlotAsync(string image, CancellationToken ct) => CacheAsync(provider, image, ct);

    internal static Task<bool> CacheAsync(MicrosandboxProvider provider, string image, CancellationToken ct)
    {
        if (!Presets.Any(p => p.Image == image))
            throw new ArgumentException("Select a listed toolchain. Custom images must already be cached.");
        return RunAsync(600, async token =>
        {
            async Task<bool> Cached() => (await provider.InspectAsync(["image", "inspect", "--format", "json", image], token)).Code == 0;
            if (await Cached()) return true;
            var result = await provider.InspectAsync(["image", "pull", "--quiet", image], token);
            if (result.Code != 0 || !await Cached())
                throw new InvalidOperationException("Could not cache the toolchain. Check registry access, rate limits and available disk space, then retry.");
            return false;
        }, ct);
    }

    private static async Task<T> RunAsync<T>(int seconds, Func<CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try { return await action(deadline.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Microsandbox setup timed out. Retry to reuse any completed downloads.");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("Could not download Microsandbox. Check access to GitHub release assets and retry.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Could not prepare Microsandbox. Check disk space and access to AGCTOR’s local data folder.");
        }
    }
}
