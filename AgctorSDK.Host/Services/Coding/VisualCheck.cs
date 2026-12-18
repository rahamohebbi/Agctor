using System.Text.Json;
using System.Text.RegularExpressions;
using AgctorSDK.Host.Services.Sandboxes;

namespace AgctorSDK.Host.Services.Coding;

public sealed record VisualFinding(string Verdict, string Evidence);
public sealed record VisualCheck(string Status, string Detail, bool Draft, SandboxApproval? Approval = null,
    bool SendToVision = false, string? Screenshot = null)
{
    public VisualFrame[] Frames { get; init; } = [];
    public string[] RefreshedFiles { get; init; } = [];
    public VisualTest[] Tests { get; init; } = [];
    internal VisualFrame? NextView => Frames.FirstOrDefault(f => f.Status == "captured" && f.Step is "page" or "alternate");
    internal IEnumerable<VisualTest> ChecksFor(VisualFrame? frame) =>
        Tests.Where(t => t.View == null || frame?.Route == Approval?.Browser?.Route && t.View == frame?.Step);
}
public sealed record VisualTest(string Name, string Status, string? View = null);
public sealed record VisualMark(string Kind, string Label, int X, int Y, int Width, int Height, string? Source = null);
public sealed record VisualFrame(string Route, string Step, int Width, int Height, string Capture, string? Before,
    bool NewPage, bool? Success, string Status = "captured", string? Detail = null, VisualMark[]? Marks = null, bool BrowserVerified = false);

// The planner may suggest a page. Only host-owned launch profiles and a relative route
// can cross the sandbox boundary. No arbitrary URL, shell or browser script in a plan.
internal static class VisualChecks
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    internal static VisualTarget Inspection(VisualTarget target, CodingState state, IReadOnlyDictionary<string,string> files)
    {
        var routes = new List<string> { target.Route };
        var created = new HashSet<string>(StringComparer.Ordinal);
        foreach (var change in state.Changes.Where(c => !c.Delete))
        {
            if (target.App == "diagram" || !change.Path.StartsWith(target.Directory, StringComparison.Ordinal)) continue;
            var route = PageRoute(target.App, target.Directory, change.Path, files);
            if (route == null) continue;
            if (!routes.Contains(route)) routes.Add(route);
            if (change.Hash == null) created.Add(route);
        }
        var selected = routes.Take(6).ToArray();
        var request = state.Input.Goal + " " + state.Plan?.Summary;
        var fullscreen = Regex.IsMatch(request, @"\bfull[\s-]?screen\b", Options) &&
            !Regex.IsMatch(request, @"\b(remove|delete|disable)\b.{0,40}\bfull[\s-]?screen\b", Options);
        return target with
        {
            Inspect = true, ExtraRoutes = string.Join(',', selected.Skip(1)), Omitted = routes.Count - selected.Length,
            NewRoutes = string.Join(',', selected.Where(created.Contains)),
            Compare = selected.Any(r => !created.Contains(r)) && !state.Input.Create,
            Fullscreen = fullscreen,
            Responsive = fullscreen || Regex.IsMatch(request, @"\b(responsive|mobile|phone|breakpoints?)\b", Options)
        };
    }

    private static bool Safe(string route) => route.Length <= 240 && Regex.IsMatch(route, @"\A/[a-zA-Z0-9_/.-]*\z") &&
        !route.Contains("//") && !route.Split('/').Any(s => s is "." or "..");

    // Only file-backed, concrete routes. Never guess a parameter or follow a link found in the DOM.
    private static string? PageRoute(string app, string directory, string file, IReadOnlyDictionary<string, string> files)
    {
        if (!file.StartsWith(directory, StringComparison.Ordinal)) return null;
        var path = file[directory.Length..];
        string? route = null;
        if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            route = "/" + path;
        else if (app == "dotnet" && path.StartsWith("Pages/", StringComparison.Ordinal) &&
            path.EndsWith(".cshtml", StringComparison.Ordinal) && !Path.GetFileName(path).StartsWith('_'))
        {
            route = path[5..^7];
            if (route.EndsWith("/Index", StringComparison.Ordinal)) route = route[..^5];
        }
        else if (app is "dev" or "start")
        {
            var relative = path.StartsWith("src/", StringComparison.Ordinal) ? path[4..] : path;
            if (Regex.IsMatch(relative, @"^app/(?:[^/]+/)*page\.(jsx?|tsx?)$"))
                route = relative[3..^Path.GetFileName(path).Length].TrimEnd('/');
            else if (Regex.IsMatch(relative, @"^pages/(?!api/|_).+\.(jsx?|tsx?|vue)$"))
            {
                route = relative[5..^Path.GetExtension(path).Length];
                if (route.EndsWith("/index", StringComparison.Ordinal)) route = route[..^6];
            }
            if (route == "") route = "/";
        }
        if (app == "dotnet" && (route != null || path.EndsWith(".razor", StringComparison.Ordinal)) &&
            files.TryGetValue(file, out var component))
        {
            var directive = Regex.Match(component, @"(?m)^\s*@page\s+""([^""]+)""", Options, TimeSpan.FromMilliseconds(100));
            if (directive.Success) route = directive.Groups[1].Value;
        }
        return route != null && Safe(route) ? route : null;
    }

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
        if (!string.IsNullOrEmpty(route) && !Safe(route))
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
            var dir = page[..(page.LastIndexOf('/') + 1)];
            while (dir.Length > 0 && changes.Any(p => p.EndsWith(".html", StringComparison.OrdinalIgnoreCase) &&
                !p.StartsWith(dir, StringComparison.Ordinal))) dir = dir[..(dir.LastIndexOf('/', dir.Length - 2) + 1)];
            app = (dir, "static", page[dir.Length..]);
            if (string.IsNullOrEmpty(route) || route == "/" || route == "/" + page)
                route = "/" + app.Entry;
        }
        if (string.IsNullOrEmpty(route))
            route = changes.Select(c => PageRoute(app.App, app.Directory, c, files)).FirstOrDefault(r => r != null) ?? "/";
        if (!Safe(route))
            throw new InvalidOperationException("The page needs an explicit app-relative route.");
        return new(app.App, app.Directory, app.Entry, route, mobile ? 390 : 1280, mobile ? 844 : 800);
    }
}
