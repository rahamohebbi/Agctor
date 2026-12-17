using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AgctorSDK.Host.Services.Sandboxes;

// Runtime adapters are trusted host registrations. The dashboard cannot supply a binary,
// arbitrary CLI flags, host volumes, credentials or a remote destination.
public interface ISandboxProvider
{
    string Id { get; }
    string Name { get; }
    string Description { get; }
    IReadOnlyList<SandboxToolchain> Toolchains => [];
    Task<SandboxResult> RunAsync(SandboxSettings settings, SandboxJob job, CancellationToken ct);
}

public sealed record SandboxToolchain(string Name, string Image, string[] Probe);
public sealed record SandboxJob(IReadOnlyDictionary<string, string> Files, string[][] Commands)
{
    public VisualTarget? Browser { get; init; }
}
public sealed record SandboxResult(int Code, string Output)
{
    public byte[]? Screenshot { get; init; }
    public BrowserFrame[]? Frames { get; init; }
    internal SandboxResult? Before { get; init; }
}
public sealed record SandboxSettings(string Provider = "off", string Image = "python:3.12-slim",
    int Cpus = 2, int MemoryMiB = 2048, int TimeoutSeconds = 120, bool Tester = true, bool Reviewer = false)
{
    // Existing policies with custom all-in-one images must keep using them.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? VisualImage { get; init; }

    internal SandboxSettings ForVisual() => this with
    {
        Image = VisualImage ?? (MicrosandboxSetup.Presets.Any(p => p.Image == Image) ? VisualBrowser.ImageName : Image)
    };
}
public sealed record SandboxPolicy(SandboxSettings Settings, Guid Revision);
public sealed record SandboxApproval(string Agent, string Project, string Suite, string Command, string Fingerprint,
    string Provider, string Image, Guid Revision, int FileCount)
{
    public VisualTarget? Browser { get; init; }
    public bool PrepareBrowser { get; init; }
    public string? PreviewWarning { get; init; }
}

public sealed class SandboxService(IEnumerable<ISandboxProvider> providers, IConfiguration configuration)
{
    private readonly Dictionary<string, ISandboxProvider> _providers = providers.ToDictionary(p => p.Id, StringComparer.Ordinal);
    private readonly string _file = Path.GetFullPath(configuration["Agctor:Sandbox:SettingsPath"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Agctor", "sandbox.json"));
    private readonly object _gate = new();
    private readonly SemaphoreSlim _slot = new(1, 1);
    private CancellationTokenSource _revoked = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public IEnumerable<ISandboxProvider> Providers => _providers.Values;

    private ISandboxProvider Resolve(string id) => _providers.TryGetValue(id, out var provider) ? provider :
        throw new InvalidOperationException("Select an available sandbox provider in Overview. Host execution is blocked.");

    internal void Validate(SandboxSettings settings)
    {
        if (settings.Provider != "off" && (string.IsNullOrEmpty(settings.Provider) || !_providers.ContainsKey(settings.Provider)))
            throw new ArgumentException("Unknown sandbox provider.");
        if (settings.Cpus is < 1 or > 4 || settings.MemoryMiB is < 256 or > 4096 || settings.TimeoutSeconds is < 5 or > 240)
            throw new ArgumentException("Choose 1–4 CPUs, 256–4096 MiB of memory and a timeout of 5–240 seconds.");
        ValidateImage(settings.Image);
        if (settings.VisualImage is { } visual)
        {
            ValidateImage(visual);
            if (visual != VisualBrowser.ImageName && MicrosandboxSetup.Presets.Any(p => p.Image == visual))
                throw new ArgumentException("Choose a browser image for visual checks, or leave it blank for automatic selection.");
        }
    }

    private static void ValidateImage(string image)
    {
        if (image is not { Length: > 0 and <= 220 } ||
            !Regex.IsMatch(image, @"\A[a-z0-9][a-z0-9._-]*(?:/[a-z0-9][a-z0-9._-]*)*(?::[a-zA-Z0-9_][a-zA-Z0-9_.-]*|@sha256:[0-9a-f]{64})\z",
                RegexOptions.CultureInvariant | RegexOptions.NonBacktracking))
            throw new ArgumentException("Use a trusted local OCI image with an explicit tag or sha256 digest.");
    }

    public SandboxPolicy Read()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_file)) return new(new(), Guid.Empty);
                var policy = JsonSerializer.Deserialize<SandboxPolicy>(File.ReadAllText(_file), Json);
                if (policy?.Settings == null || policy.Revision == Guid.Empty) throw new JsonException();
                Validate(policy.Settings);
                return policy;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                throw new InvalidOperationException("Invalid sandbox settings. Execution blocked. Save a new configuration in Overview.");
            }
        }
    }

    public SandboxPolicy Save(SandboxSettings settings)
    {
        Validate(settings);
        var policy = new SandboxPolicy(settings, Guid.NewGuid());
        CancellationTokenSource previous;
        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            string temporary = _file + "." + policy.Revision.ToString("N");
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(policy, Json));
                File.Move(temporary, _file, true);
            }
            finally { File.Delete(temporary); }
            previous = _revoked;
            _revoked = new();
        }
        previous.Cancel();
        previous.Dispose();
        return policy;
    }

    internal (SandboxPolicy Policy, ISandboxProvider Provider) ForAgent(string agent, bool visual = false)
    {
        var policy = Read();
        var settings = policy.Settings;
        var provider = Resolve(settings.Provider);
        if (!(agent switch { "Tester" => settings.Tester, "Reviewer" => settings.Reviewer, _ => false }))
            throw new InvalidOperationException($"Sandbox access for {agent} is disabled in Overview.");
        return (visual ? policy with { Settings = settings.ForVisual() } : policy, provider);
    }

    // The only dashboard probe runs a fixed command with synthetic input and no project data.
    public Task CheckAsync(SandboxSettings settings, CancellationToken ct, bool visual = false) =>
        ExclusiveAsync(async () =>
        {
            Validate(settings);
            await CheckInSlotAsync(visual ? settings.ForVisual() : settings, ct, visual);
            return true;
        }, ct);

    internal async Task CheckInSlotAsync(SandboxSettings settings, CancellationToken ct, bool visual = false)
    {
        Validate(settings);
        var provider = Resolve(settings.Provider);
        if (visual || settings.Image == VisualBrowser.ImageName)
        {
            var target = new VisualTarget("static", "", "index.html", "/index.html", 390, 844);
            var sample = new SandboxJob(new Dictionary<string, string>
            {
                ["index.html"] = "<!doctype html><h1>AGCTOR</h1><button>Sample</button>",
                [VisualBrowser.DriverPath] = VisualBrowser.Driver.Value
            }, [VisualBrowser.Command(target)]) { Browser = target };
            var captured = await RunInSlotAsync(provider, settings, sample, null, ct);
            if (captured.Code != 0) throw new InvalidOperationException(VisualBrowser.Failure(captured.Code));
            VisualBrowser.Sanitize(captured.Screenshot, target);
            return;
        }
        List<string[]> commands = [["cat", "probe.txt"]];
        if (provider.Toolchains.FirstOrDefault(p => p.Image == settings.Image) is { } tool)
            commands.Add(tool.Probe);
        var probe = new SandboxJob(new Dictionary<string, string> { ["probe.txt"] = "agctor-ready" }, commands.ToArray());
        var result = await RunInSlotAsync(provider, settings with { TimeoutSeconds = Math.Min(20, settings.TimeoutSeconds) }, probe, null, ct);
        if (result.Code != 0 || !result.Output.Contains("agctor-ready", StringComparison.Ordinal))
        {
            if (result.Output.Contains("socket path is too long", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Microsandbox needs a shorter socket path. Configure a short, private Agctor:Sandbox:RuntimeRoot.");
            if (result.Output.Contains("image not cached", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("This image is unavailable to the offline VM. Check the image cache and registry credentials.");
            if (result.Output.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Sandbox launch was denied. Check virtualization and runtime permissions for the AGCTOR host.");
            throw new InvalidOperationException("Check failed. Verify virtualization, the cached image, /bin/sh, tar and the selected toolchain. No project was sent.");
        }
    }

    internal async Task<T> ExclusiveAsync<T>(Func<Task<T>> action, CancellationToken ct, bool wait = false)
    {
        if (!await _slot.WaitAsync(wait ? Timeout.Infinite : 0, ct)) throw new InvalidOperationException("Sandbox is busy. Retry when the current job finishes.");
        try { return await action(); }
        finally { _slot.Release(); }
    }

    internal Task<SandboxResult> RunAsync(ISandboxProvider provider, SandboxSettings settings, SandboxJob job,
        SandboxApproval? approval, CancellationToken ct) =>
        ExclusiveAsync(() => RunInSlotAsync(provider, settings, job, approval, ct), ct);

    private async Task<SandboxResult> RunInSlotAsync(ISandboxProvider provider, SandboxSettings settings, SandboxJob job,
        SandboxApproval? approval, CancellationToken ct)
    {
        CancellationToken revoked;
        lock (_gate)
        {
            if (approval != null)
            {
                var current = ForAgent(approval.Agent, approval.Suite == "visual");
                if (current.Policy.Revision != approval.Revision || current.Policy.Settings != settings || current.Provider != provider ||
                    approval.Image != settings.Image || approval.Browser != job.Browser)
                    throw new InvalidOperationException("Sandbox settings changed. Request fresh approval.");
            }
            revoked = _revoked.Token;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, revoked);
        try
        {
            if (approval?.PrepareBrowser == true)
            {
                if (provider is not MicrosandboxProvider micro || job.Browser == null ||
                    approval.Suite != "visual" || settings.Image != VisualBrowser.ImageName)
                    throw new InvalidOperationException("Only the approved Microsandbox browser can be prepared.");
                // Registry access is limited to the fixed browser image. The VM still runs offline.
                await MicrosandboxSetup.CacheAsync(micro, settings.Image, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
            }
            deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            var result = await provider.RunAsync(settings, job, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(revoked.IsCancellationRequested ? "Sandbox policy changed. Job cancelled." : "Sandbox time limit reached.");
        }
    }
}
