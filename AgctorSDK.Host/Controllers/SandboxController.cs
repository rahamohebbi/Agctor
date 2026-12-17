using AgctorSDK.Host.Services.Sandboxes;
using Microsoft.AspNetCore.Mvc;

namespace AgctorSDK.Host.Controllers;

[ApiController, LocalDashboard, Route("api/sandbox"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(4096)]
public sealed class SandboxController(SandboxService service) : ControllerBase
{
    [HttpGet]
    public IActionResult Get()
    {
        var providers = service.Providers.Select(p => new { p.Id, p.Name, p.Description });
        try { return Ok(new { providers, settings = service.Read().Settings }); }
        catch (InvalidOperationException ex) { return Ok(new { providers, settings = new SandboxSettings(), error = ex.Message }); }
    }

    [HttpPut]
    public IActionResult Save(SandboxSettings settings) => Ok(service.Save(settings).Settings);

    [HttpPost("check")]
    public async Task<IActionResult> Check(SandboxSettings settings, CancellationToken ct)
    {
        await service.CheckAsync(settings, ct);
        return NoContent();
    }
}
