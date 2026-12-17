using System.Text.Json;
using System.Text.RegularExpressions;
using AgctorSDK.Host.Services.Sandboxes;

namespace AgctorSDK.Host.Services.Coding;

public sealed record VisualFinding(string Verdict, string Evidence);
public sealed record VisualCheck(string Status, string Detail, bool Draft, SandboxApproval? Approval = null,
    bool SendToVision = false, string? Screenshot = null);

// The planner may suggest a page. Only host-owned launch profiles and a relative route
// can cross the sandbox boundary. No arbitrary URL, shell or browser script in a plan.
internal static class VisualChecks
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    internal static bool Needed(CodingState state) =>
        !string.IsNullOrWhiteSpace(state.Plan?.VisualPath) ||
        state.Changes.Any(c => Path.GetExtension(c.Path).ToLowerInvariant() is
            ".html" or ".css" or ".scss" or ".razor" or ".cshtml" or ".vue" or ".svelte" or ".tsx" or ".jsx") ||
        state.Changes.Any(c => Path.GetExtension(c.Path).ToLowerInvariant() is ".js" or ".ts" or ".mjs" or ".cs" or ".py" &&
            (Regex.IsMatch(state.Input.Goal + " " + state.Plan?.Summary,
                @"\b(ui|visual(?:ly)?|screenshot|layout|button|navbar|toolbar|dialog|responsive|stylesheet|fullscreen|full screen|sidebar|dark mode|dropdown|modal)\b", Options) ||
             c.Edits.Any(e => Regex.IsMatch(e.Replace, @"\b(document\.(?:querySelector|getElementById|createElement)|classList|innerHTML)\b", Options))));

    // A chat may include other repositories. Send only the one affected project.
    internal static CodingState Scope(CodingState state)
    {
        if (!state.Input.Multi) return state;
        var projects = state.Changes.Select(c => state.Input.Target(c.Path)).Distinct(StringComparer.Ordinal).ToArray();
        if (projects.Length != 1 || state.Plan == null || state.Plan.Files.Any(f => state.Input.Target(f.Path) != projects[0]))
            throw new InvalidOperationException("Check one changed project at a time to keep sandbox inputs isolated.");
        var project = projects[0];
        var start = project.Length + 1;
        return new CodingState(state.Input with { Project = project, Projects = null, Create = state.Input.Create && project == state.Input.Project })
        {
            Plan = state.Plan with { Files = state.Plan.Files.Select(f => f with { Path = f.Path[start..] }).ToArray() },
            Changes = state.Changes.Select(c => c with { Path = c.Path[start..] }).ToList(),
            Applied = state.Applied, Disposition = state.Disposition
        };
    }

    internal static VisualTarget Resolve(IReadOnlyDictionary<string, string> files, CodingState state)
    {
        var changes = state.Changes.Where(c => !c.Delete).Select(c => c.Path).ToArray();
        var route = state.Plan?.VisualPath?.Trim();
        if (!string.IsNullOrEmpty(route) && (route.Length > 240 ||
            !Regex.IsMatch(route, @"\A/[a-zA-Z0-9_/.-]*\z") || route.Contains("//") || route.Split('/').Any(p => p is "." or "..")))
            throw new InvalidOperationException("The proposed UI route is unsafe. Use an app-relative path such as /dashboard.");
        var mobile = Regex.IsMatch(state.Input.Goal, @"\b(mobile|phone|narrow screen)\b", Options);
        var candidates = new List<(string Directory, string App, string Entry)>();
        foreach (var (path, content) in files)
        {
            var folder = path[..(path.LastIndexOf('/') + 1)];
            if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) &&
                content.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase))
                candidates.Add((folder, "dotnet", Path.GetFileName(path)));
            if (Path.GetFileName(path) != "package.json" || !changes.Any(c => c.StartsWith(folder, StringComparison.Ordinal))) continue;
            using var manifest = JsonDocument.Parse(content);
            if (manifest.RootElement.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object)
            {
                if (scripts.TryGetProperty("dev", out _)) candidates.Add((folder, "dev", "package.json"));
                else if (scripts.TryGetProperty("start", out _)) candidates.Add((folder, "start", "package.json"));
            }
        }
        var html = changes.FirstOrDefault(p => p.EndsWith(".html", StringComparison.OrdinalIgnoreCase));
        var web = candidates.Where(c => changes.Any(p => p.StartsWith(c.Directory, StringComparison.Ordinal)))
            .OrderByDescending(c => c.Directory.Length).ToArray();
        var app = web.FirstOrDefault();
        if (web.Length > 1 && web.Skip(1).Any(other => other.Directory == app.Directory ||
                !app.Directory.StartsWith(other.Directory, StringComparison.Ordinal)))
            throw new InvalidOperationException("More than one web app matches the edits. Choose a single app for visual testing.");
        if (app.App == null)
        {
            var page = html ?? files.Keys.Where(p => p == "index.html" || p.EndsWith("/index.html", StringComparison.Ordinal) &&
                    changes.Any(c => c.StartsWith(p[..^"index.html".Length], StringComparison.Ordinal)))
                .OrderByDescending(p => p.Length).FirstOrDefault();
            if (page == null) throw new InvalidOperationException("No static page, npm dev/start script or ASP.NET web project found for these changes.");
            app = (page[..(page.LastIndexOf('/') + 1)], "static", Path.GetFileName(page));
            if (string.IsNullOrEmpty(route) || route == "/" || route == "/" + page)
                route = "/" + app.Entry;
        }
        if (app.App == "dotnet" && string.IsNullOrEmpty(route))
        {
            var page = changes.FirstOrDefault(p => p.StartsWith(app.Directory + "Pages/", StringComparison.Ordinal) &&
                p.EndsWith(".cshtml", StringComparison.Ordinal) && !Path.GetFileName(p).StartsWith('_'));
            if (page != null)
            {
                route = page[(app.Directory.Length + 5)..^7];
                if (route.EndsWith("/Index", StringComparison.Ordinal)) route = route[..^5];
            }
        }
        if (string.IsNullOrEmpty(route)) route = "/";
        if (!Regex.IsMatch(route, @"\A/[a-zA-Z0-9_/.-]*\z") || route.Contains("//"))
            throw new InvalidOperationException("The page needs an explicit app-relative route.");
        return new(app.App, app.Directory, app.Entry, route, mobile ? 390 : 1280, mobile ? 844 : 800);
    }
}
