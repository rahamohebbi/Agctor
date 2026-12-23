using Microsoft.AspNetCore.Mvc;

namespace AgctorSDK.Host.ViewComponents;

/// <summary>Display an indexed project's graph, or set the project attribute later.</summary>
public sealed class SourceGraphViewComponent : ViewComponent
{
    public IViewComponentResult Invoke(string? project = null) => View("Default", project ?? string.Empty);
}
