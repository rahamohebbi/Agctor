using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace AgctorSDK.Host.Controllers;

public sealed class LocalDashboardAttribute : ActionFilterAttribute
{
    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        var remote = context.HttpContext.Connection.RemoteIpAddress;
        var origin = request.Headers.Origin.ToString();
        if (remote != null && !IPAddress.IsLoopback(remote) ||
            !Uri.TryCreate($"{request.Scheme}://{request.Host}", UriKind.Absolute, out var host) || !host.IsLoopback ||
            request.Headers["X-Agctor-Coding"] != "1" ||
            origin.Length > 0 && !origin.Equals(host.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase) ||
            request.Headers["Sec-Fetch-Site"].ToString() is not ("" or "same-origin"))
        {
            context.Result = new ObjectResult(new { error = "Open the dashboard directly on localhost." }) { StatusCode = 403 };
            return;
        }
        var result = await next();
        if (result.Exception is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            result.Result = new ObjectResult(new { error = result.Exception.Message }) { StatusCode = result.Exception is ArgumentException ? 400 : 409 };
            result.ExceptionHandled = true;
        }
    }
}
