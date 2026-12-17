using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace AgctorSDK.Host.Services.Sandboxes;

// No package manager, remote install script, PATH changes or elevation. Only the two
// expected files from an immutable, hash-pinned release can reach the runtime directory.
public sealed class MicrosandboxInstaller(HttpClient http, MicrosandboxProvider provider)
{
    internal const string Version = "0.8.5";
    internal sealed record Bundle(string Platform, string Sha256, string Firmware);
    internal static Bundle? Current => (OperatingSystem.IsMacOS(), OperatingSystem.IsLinux(),
        OperatingSystem.IsWindows(), RuntimeInformation.OSArchitecture) switch
    {
        (true, _, _, Architecture.Arm64) => new("darwin-aarch64", "5dc0644162ea8793f9e6e37c5162315d7b727f0adbf4019147f7734d191fdbe9", "libkrunfw.5.dylib"),
        (_, true, _, Architecture.Arm64) => new("linux-aarch64", "ecdaee4176898c22770769d346ad8710eb9b0b68afd643df1bd6a29b1cea281d", "libkrunfw.so.5.6.1"),
        (_, true, _, Architecture.X64) => new("linux-x86_64", "2c1148cdc22d158a12e825fa597dda43234cce50d86134ed1f6d6ab23f630a2b", "libkrunfw.so.5.6.1"),
        (_, _, true, Architecture.Arm64) => new("windows-aarch64", "86afddcae2e1532bd66c33ef4edf7a0502659714ae4052bab85d9eadc60d478e", "libkrunfw.dll"),
        (_, _, true, Architecture.X64) => new("windows-x86_64", "3bb2a14098c31b83be35ba91c95d59c411d0ddb0e6e62939183122d6c6957ac2", "libkrunfw.dll"),
        _ => null
    };

    internal async Task InstallAsync(CancellationToken ct)
    {
        var bundle = Current ?? throw new InvalidOperationException("Unsupported Microsandbox platform.");
        if (provider.HasOverride || provider.FindExecutable() != null)
            throw new InvalidOperationException("An existing or configured runtime will not be overwritten.");
        var target = provider.ManagedHome;
        var parent = Path.GetDirectoryName(target)!;
        if (!Path.IsPathFullyQualified(target) || Directory.Exists(target))
            throw new InvalidOperationException("Check the managed runtime folder. Installation requires a new, absolute location.");
        var staging = Path.Combine(parent, ".msb-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(staging);
        else Directory.CreateDirectory(staging, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var archive = Path.Combine(staging, "runtime.tar.gz");
            using (var response = await DownloadAsync(bundle, ct))
            {
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var file = new FileStream(archive, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true);
                var buffer = new byte[81920];
                int count;
                while ((count = await source.ReadAsync(buffer, ct)) > 0)
                {
                    if (file.Position + count > 64 * 1024 * 1024) throw new InvalidOperationException("Unexpected runtime download size.");
                    await file.WriteAsync(buffer.AsMemory(0, count), ct);
                }
                file.Position = 0;
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)) != bundle.Sha256)
                    throw new InvalidOperationException("Microsandbox SHA-256 verification failed. Nothing was installed.");
                file.Position = 0;
                await UnpackAsync(file, bundle, staging, ct);
            }
            File.Delete(archive);
            ct.ThrowIfCancellationRequested();
            Directory.Move(staging, target);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, true); }
    }

    private async Task<HttpResponseMessage> DownloadAsync(Bundle bundle, CancellationToken ct)
    {
        var url = $"https://github.com/superradcompany/microsandbox/releases/download/v{Version}/microsandbox-{bundle.Platform}.tar.gz";
        var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Found)
        {
            var redirect = response.Headers.Location;
            response.Dispose();
            if (redirect is not { IsAbsoluteUri: true, Scheme: "https", Host: "release-assets.githubusercontent.com", IsDefaultPort: true, UserInfo: "" })
                throw new InvalidOperationException("Unexpected Microsandbox download destination.");
            response = await http.GetAsync(redirect, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        if (response.StatusCode == System.Net.HttpStatusCode.OK) return response;
        response.Dispose();
        throw new HttpRequestException("Release unavailable.");
    }

    internal static async Task UnpackAsync(Stream archive, Bundle bundle, string staging, CancellationToken ct)
    {
        var cli = OperatingSystem.IsWindows() ? "msb.exe" : "msb";
        var bin = Directory.CreateDirectory(Path.Combine(staging, "bin")).FullName;
        var lib = Directory.CreateDirectory(Path.Combine(staging, "lib")).FullName;
        using var gzip = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true);
        await using var reader = new TarReader(gzip);
        while (await reader.GetNextEntryAsync(cancellationToken: ct) is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) ||
                entry.Name != cli && entry.Name != bundle.Firmware || entry.Length is <= 0 or > 100 * 1024 * 1024)
                throw new InvalidDataException("Unexpected runtime file.");
            var path = Path.Combine(entry.Name == cli ? bin : lib, entry.Name);
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            await entry.DataStream!.CopyToAsync(output, ct);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        if (!File.Exists(Path.Combine(bin, cli)) || !File.Exists(Path.Combine(lib, bundle.Firmware)))
            throw new InvalidDataException("Incomplete runtime bundle.");
        if (OperatingSystem.IsMacOS()) File.CreateSymbolicLink(Path.Combine(lib, "libkrunfw.dylib"), bundle.Firmware);
        if (OperatingSystem.IsLinux())
        {
            File.CreateSymbolicLink(Path.Combine(lib, "libkrunfw.so.5"), bundle.Firmware);
            File.CreateSymbolicLink(Path.Combine(lib, "libkrunfw.so"), "libkrunfw.so.5");
        }
    }
}
