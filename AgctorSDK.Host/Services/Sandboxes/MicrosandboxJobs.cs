namespace AgctorSDK.Host.Services.Sandboxes;

public sealed record MicrosandboxRequest(Guid Id, SandboxSettings Settings, bool Install, bool Pull, bool Visual = false)
{
    internal SandboxSettings Target => Visual ? Settings.ForVisual() : Settings;
}
public sealed record MicrosandboxJob(MicrosandboxRequest Request, string Stage = "waiting", string Status = "running",
    MicrosandboxStatus? Runtime = null, bool? Cached = null, string? Error = null)
{
    public bool Active => Status is "running" or "cancelling";
}

// One local sandbox slot. Keep the latest immutable snapshot after the worker releases it so
// returning dashboards can display the outcome, even if the draft provider was never saved.
public sealed class MicrosandboxJobs(SandboxService sandbox, MicrosandboxSetup setup,
    ILogger<MicrosandboxJobs> logger) : BackgroundService
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _pending = new(0, 1);
    private MicrosandboxJob? _latest;
    private CancellationTokenSource? _cancel;

    public MicrosandboxJob? Latest { get { lock (_gate) return _latest; } }

    public MicrosandboxJob Start(MicrosandboxRequest request)
    {
        if (request.Id == Guid.Empty || request.Settings?.Provider != "microsandbox")
            throw new ArgumentException("Select Microsandbox and supply a setup ID.");
        sandbox.Validate(request.Settings);
        if (request.Pull && !MicrosandboxSetup.Presets.Any(p => p.Image == request.Target.Image))
            throw new ArgumentException("Custom images must already be cached.");
        lock (_gate)
        {
            // Retries and other tabs join the active run. Never queue another download.
            if (_latest != null && (_latest.Active || _latest.Request.Id == request.Id)) return _latest;
            _cancel = new();
            _latest = new(request);
            _pending.Release();
            return _latest;
        }
    }

    public MicrosandboxJob Cancel(Guid id)
    {
        lock (_gate)
        {
            if (_latest == null || _latest.Request.Id != id) throw new KeyNotFoundException("This setup is no longer current.");
            if (_latest.Status == "running")
            {
                _latest = _latest with { Status = "cancelling" };
                _ = _cancel!.CancelAsync();
            }
            return _latest;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await _pending.WaitAsync(stoppingToken);
            MicrosandboxRequest request;
            CancellationToken token;
            lock (_gate) { request = _latest!.Request; token = _cancel!.Token; }
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, token);
            string? error = null;
            try
            {
                await sandbox.ExclusiveAsync(() => VerifyAsync(request, lifetime.Token), lifetime.Token, wait: true);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (InvalidOperationException ex) { error = ex.Message; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Microsandbox setup {Id} failed", request.Id);
                error = "Microsandbox setup failed. Check the host logs and retry.";
            }
            lock (_gate)
            {
                _latest = _latest! with
                {
                    Status = error != null ? "failed" : lifetime.IsCancellationRequested ? "cancelled" : "completed",
                    Error = error
                };
                _cancel!.Dispose();
                _cancel = null;
            }
        }
    }

    private async Task<bool> VerifyAsync(MicrosandboxRequest request, CancellationToken ct)
    {
        lock (_gate) _latest = _latest! with { Stage = "runtime" };
        var runtime = await setup.StatusInSlotAsync(request.Install, ct);
        lock (_gate) _latest = _latest! with { Runtime = runtime };
        if (runtime.Issue != null || !runtime.Installed)
            throw new InvalidOperationException(runtime.Issue ?? "Microsandbox needs to be installed. Select Install & verify.");
        if (request.Pull)
        {
            lock (_gate) _latest = _latest! with { Stage = "cache" };
            var cached = await setup.PrepareInSlotAsync(request.Target.Image, ct);
            lock (_gate) _latest = _latest! with { Cached = cached };
        }
        lock (_gate) _latest = _latest! with { Stage = "probe" };
        await sandbox.CheckInSlotAsync(request.Target, ct, request.Visual);
        return true;
    }
}
