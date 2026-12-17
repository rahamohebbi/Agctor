using AgctorSDK.Host.Services.Sandboxes;
using Microsoft.AspNetCore.Mvc;

namespace AgctorSDK.Host.Controllers;

[ApiController, LocalDashboard, Route("api/sandbox"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(4096)]
public sealed class SandboxController(SandboxService service, MicrosandboxSetup setup, MicrosandboxJobs jobs) : ControllerBase
{
    [HttpGet]
    public IActionResult Get()
    {
        var providers = service.Providers.Select(p => new { p.Id, p.Name, p.Description });
        var progress = Progress();
        try { return Ok(new { providers, progress, settings = service.Read().Settings }); }
        catch (InvalidOperationException ex) { return Ok(new { providers, progress, settings = new SandboxSettings(), error = ex.Message }); }
    }

    private static readonly object[] Toolchains = MicrosandboxSetup.Presets.Select(p => new { p.Name, p.Image }).ToArray();

    private object Progress(MicrosandboxJob? job = null) => new
    {
        job = job ?? jobs.Latest, release = MicrosandboxInstaller.Version, toolchains = Toolchains
    };

    [HttpGet("microsandbox/setup")]
    public IActionResult ProgressSnapshot() => Ok(Progress());

    [HttpPost("microsandbox/setup")]
    public IActionResult StartSetup(MicrosandboxRequest request) => Accepted(Progress(jobs.Start(request)));

    [HttpPost("microsandbox/setup/{id:guid}/cancel")]
    public IActionResult CancelSetup(Guid id) => Ok(Progress(jobs.Cancel(id)));

    [HttpGet("microsandbox")]
    public async Task<IActionResult> Microsandbox(CancellationToken ct)
    {
        if (jobs.Latest is { Active: true } running) return Ok(Progress(running));
        var runtime = await setup.StatusAsync(false, ct);
        return Ok(new { runtime, release = MicrosandboxInstaller.Version, toolchains = Toolchains });
    }

    [HttpPost("microsandbox/install")]
    public async Task<IActionResult> Install(CancellationToken ct) => Ok(await setup.StatusAsync(true, ct));

    public sealed record ToolchainRequest(string Image);

    [HttpPost("microsandbox/prepare")]
    public async Task<IActionResult> Prepare(ToolchainRequest request, CancellationToken ct) =>
        Ok(new { cached = await setup.PrepareAsync(request.Image, ct) });

    [HttpPut]
    public IActionResult Save(SandboxSettings settings) => Ok(service.Save(settings).Settings);

    [HttpPost("check")]
    public async Task<IActionResult> Check(SandboxSettings settings, CancellationToken ct, [FromQuery] bool visual = false)
    {
        await service.CheckAsync(settings, ct, visual);
        return NoContent();
    }
}
