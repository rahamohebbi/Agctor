using System.Text.Json;
using System.Text;
using AgctorSDK.CodeGraph.Workspace;
using AgctorSDK.Host.Services.Sandboxes;

namespace AgctorSDK.Host.Services.Coding;

// Agents can request a detected suite only. No API accepts a shell command or arbitrary host path.
public interface IAgentSandbox
{
    SandboxApproval? Prepare(string agent, string project, string suite, CodingState? draft, CancellationToken ct);
    Task<SandboxResult> ExecuteAsync(SandboxApproval approval, CodingState? draft, CancellationToken ct);
}

public sealed class ProjectChecks(CodingWorkspace workspace, SandboxService sandbox, IWebHostEnvironment? host = null) : IAgentSandbox
{
    public SandboxApproval? Prepare(string agent, string project, string suite, CodingState? draft, CancellationToken ct) =>
        Plan(agent, project, suite, draft, ct).Approval;

    public async Task<SandboxResult> ExecuteAsync(SandboxApproval approval, CodingState? draft, CancellationToken ct)
    {
        var (current, job, provider, settings, baseline) = Plan(approval.Agent, approval.Project, approval.Suite, draft, ct);
        if (current != approval)
            throw new InvalidOperationException("Project, test command or sandbox policy changed. Request fresh approval.");
        var result = await sandbox.RunAsync(provider, settings, job, approval, ct);
        if (result.Code != 0 || baseline == null) return result;
        // Never expose the pre-edit files to the edited application or reuse its running processes.
        try
        {
            var before = await sandbox.RunAsync(provider, settings, baseline, approval, ct);
            return result with { Before = before };
        }
        catch (InvalidOperationException) when (!ct.IsCancellationRequested)
        {
            // Preserve the actual screenshot when the original app cannot launch.
            return result;
        }
    }

    private (SandboxApproval? Approval, SandboxJob Job, ISandboxProvider Provider, SandboxSettings Settings, SandboxJob? Baseline)
        Plan(string agent, string project, string suite, CodingState? draft, CancellationToken ct)
    {
        var visual = suite == "visual" ? draft : null;
        if (suite == "visual")
        {
            if (visual == null || visual.Input.Multi || visual.Input.Project != project || visual.Changes.Count == 0 ||
                visual.Disposition != (visual.Applied ? "merged" : "proposed") ||
                agent != (visual.Applied ? "Tester" : "Reviewer"))
                throw new ArgumentException("Visual checks require one project and a current draft or merge.");
            if (visual.Applied) draft = null;
        }
        else if (suite is not ("unit" or "integration" or "test" or "coding") || (agent == "Reviewer") != (draft != null))
            throw new ArgumentException("Unsupported sandbox request.");
        var (policy, provider) = sandbox.ForAgent(agent, visual != null);
        var root = workspace.Project(project);
        var agctor = AgctorCheckout.Matches(root);
        if (suite == "coding" && !agctor) throw new InvalidOperationException("Coding tests require an AGCTOR checkout.");
        if (agctor && visual == null && provider is MicrosandboxProvider && provider.Toolchains.Any(t => t.Image == policy.Settings.Image))
            throw new InvalidOperationException("AGCTOR tests need a custom offline sandbox image with the .NET 10 SDK, cached NuGet packages and Git. Choose it in Overview. General unit tests also need the .NET 8 runtime.");
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        int bytes = 0;
        foreach (var relative in SourceFiles.Enumerate(root, ct))
        {
            if (Excluded(relative)) continue;
            var path = SourceFiles.Resolve(root, relative);
            var text = new FileInfo(path).Length == 0 ? "" : SourceFiles.Read(path);
            bytes += Encoding.UTF8.GetByteCount(text);
            if (files.Count >= 5000 || bytes > 32 * 1024 * 1024)
                throw new InvalidOperationException("Sandbox input exceeds 5,000 files or 32 MiB. Choose a smaller project.");
            files.Add(relative, text);
        }

        // The source policy excludes vendor folders and minified scripts. Supply only
        // the two public Host assets that the integration tests load, bound to approval.
        if (agctor && visual == null && suite != "unit" && host != null && files.ContainsKey(AgctorCheckout.TestProject))
        {
            foreach (var (path, asset) in DiagramPreview.BundledAssets(host.WebRootFileProvider))
            {
                bytes += Encoding.UTF8.GetByteCount(asset);
                if (files.Count >= 5000 || bytes > 32 * 1024 * 1024)
                    throw new InvalidOperationException("Sandbox input exceeds 5,000 files or 32 MiB.");
                files.Add(AgctorCheckout.Host + "wwwroot/" + path, asset);
            }
        }

        if (draft != null)
        {
            if (draft.Input.Multi || draft.Input.Project != project || draft.Disposition != "proposed" || draft.Applied)
                throw new InvalidOperationException("Select an unmerged proposal for this project.");
            foreach (var change in draft.Changes)
            {
                if (Excluded(change.Path)) throw new InvalidOperationException("This draft includes a sandbox-excluded file.");
                files.TryGetValue(change.Path, out var source);
                if ((source == null ? null : SourceFiles.Hash(source)) != change.Hash)
                    throw new InvalidOperationException($"{change.Path} changed. Request fresh approval.");
            }
            CodingReviewer.Inspect(root, draft, ct);
            foreach (var change in draft.Changes)
            {
                files.TryGetValue(change.Path, out var source);
                if (source != null) bytes -= Encoding.UTF8.GetByteCount(source);
                if (change.Delete) files.Remove(change.Path);
                else
                {
                    var updated = CodingWorkspace.Render(source, change.Edits);
                    bytes += Encoding.UTF8.GetByteCount(updated);
                    files[change.Path] = updated;
                }
                if (files.Count > 5000 || bytes > 32 * 1024 * 1024)
                    throw new InvalidOperationException("Sandbox input exceeds 5,000 files or 32 MiB. Choose a smaller project.");
            }
        }

        VisualTarget? browser = null;
        string? previewWarning = null;
        SandboxJob? baseline = null;
        if (visual != null)
        {
            foreach (var change in visual.Changes)
            {
                if (Excluded(change.Path) || (change.Delete ? files.ContainsKey(change.Path) :
                    !files.TryGetValue(change.Path, out var source) || SourceFiles.Hash(source) != change.ResultHash))
                    throw new InvalidOperationException("The visual change is stale or excluded from the sandbox. Review the files again.");
            }
            browser = VisualChecks.Resolve(files, visual);
            var original = browser;
            var sourceFiles = files;
            var image = policy.Settings.Image;
            if (image == VisualBrowser.ImageName && browser.App == "dotnet")
            {
                if (!DiagramPreview.Matches(browser, visual, files))
                    throw new InvalidOperationException("For a full ASP.NET app, set a local browser image under Visual checks in Overview. It needs the .NET SDK, cached packages, Chromium and Node.js. Your test toolchain can stay unchanged.");
                (browser, files) = DiagramPreview.Create(browser, files, host?.WebRootFileProvider);
                var omitted = visual.Changes.Where(c => !c.Delete && Path.GetExtension(c.Path) is ".js" or ".mjs" or ".ts" or ".css")
                    .Where(c => !files.Keys.Any(asset => c.Path == original.Directory + "wwwroot/" + asset))
                    .Select(c => c.Path).ToArray();
                if (omitted.Length > 0)
                    previewWarning = $"The isolated diagram uses chat-diagrams.js. It does not load {string.Join(", ", omitted)}.";
            }
            browser = VisualChecks.Inspection(browser, visual, files);
            if (browser.Compare)
            {
                var previous = Previous(sourceFiles, visual);
                if (previous != null && browser.App == "diagram")
                {
                    try { previous = DiagramPreview.Create(original, previous, host?.WebRootFileProvider).Item2; }
                    catch (InvalidOperationException) { previous = null; }
                    catch (KeyNotFoundException) { previous = null; }
                }
                if (previous == null) browser = browser with { Compare = false };
                else
                {
                    var routes = browser.Routes.Where(r => !browser.IsNew(r)).ToArray();
                    var prior = browser with { Route = routes[0], ExtraRoutes = string.Join(',', routes.Skip(1)),
                        Fullscreen = false, Responsive = browser.Responsive && routes[0] == browser.Route };
                    previous.Add(VisualBrowser.DriverPath, VisualBrowser.Driver.Value);
                    baseline = new(previous, [VisualBrowser.Command(prior)]) { Browser = browser };
                }
            }
        }
        string[][] commands = browser == null ? Commands(files, suite).ToArray() : [VisualBrowser.Command(browser)];
        if (commands.Length > 64) throw new InvalidOperationException("Too many test projects. Choose a smaller project.");
        var job = new SandboxJob(files, commands) { Browser = browser };
        if (commands.Length == 0) return (null, job, provider, policy.Settings, null);
        var description = string.Join(" && ", commands.Select(parts => string.Join(' ', parts.Select(p =>
            p.Any(c => char.IsWhiteSpace(c) || !char.IsAsciiLetterOrDigit(c) && !"./:_-".Contains(c)) ? JsonSerializer.Serialize(p) : p))));
        var fileCount = files.Count;
        if (browser != null)
        {
            files.Add(VisualBrowser.DriverPath, VisualBrowser.Driver.Value);
            var page = browser.App == "diagram" ? "Mermaid component · sample diagram" : $"{browser.App} · {browser.Directory}{browser.Entry}";
            description = $"{page} → {string.Join(", ", browser.Routes)} · {browser.Width}×{browser.Height}" +
                (browser.Responsive ? " + alternate viewport" : "") + (browser.Fullscreen ? " · Fullscreen & Escape" : "") +
                (browser.Omitted > 0 ? $" · {browser.Omitted} more pages outside this check" : "");
        }
        // Bind the approval to the actual filtered inputs, argument boundaries and provider settings.
        // Both views of unchanged files share the same immutable strings. Hash
        // those bytes once per plan, never across approvals or disk rescans.
        var hashes = new Dictionary<string, string>(ReferenceEqualityComparer.Instance);
        string Digest(string source)
        {
            ct.ThrowIfCancellationRequested();
            if (!hashes.TryGetValue(source, out var hash)) hashes[source] = hash = SourceFiles.Hash(source);
            return hash;
        }
        var fingerprint = SourceFiles.Hash(JsonSerializer.Serialize(new
        {
            policy, commands, files = files.Select(pair => new { pair.Key, Hash = Digest(pair.Value) })
        }));
        if (baseline != null)
            fingerprint = SourceFiles.Hash(JsonSerializer.Serialize(new
            {
                fingerprint, baseline.Commands, files = baseline.Files.Select(pair => new { pair.Key, Hash = Digest(pair.Value) })
            }));
        var approval = new SandboxApproval(agent, project, suite, description, fingerprint, provider.Name,
            policy.Settings.Image, policy.Revision, fileCount)
        {
            Browser = browser,
            PreviewWarning = previewWarning,
            PrepareBrowser = browser != null && provider is MicrosandboxProvider && policy.Settings.Image == VisualBrowser.ImageName
        };
        return (approval, job, provider, policy.Settings, baseline);
    }

    private static SortedDictionary<string,string>? Previous(SortedDictionary<string,string> current, CodingState state)
    {
        var files = new SortedDictionary<string,string>(current, StringComparer.Ordinal);
        foreach (var change in state.Changes)
        {
            if (change.Hash == null) { files.Remove(change.Path); continue; }
            string source;
            if (change.Delete) source = change.Edits.Single().Search;
            else
            {
                if (change.Undo == null) return null;
                source = files[change.Path];
                foreach (var range in change.Undo.Reverse())
                    source = source.Remove(range.Offset, range.Length).Insert(range.Offset, range.Original);
            }
            if (SourceFiles.Hash(source) != change.Hash) return null;
            files[change.Path] = source;
        }
        if (files.Count > 5000 || files.Values.Sum(v => (long)Encoding.UTF8.GetByteCount(v)) > 32 * 1024 * 1024) return null;
        return files;
    }

    private static bool Excluded(string relative) =>
        Path.GetFileName(relative).StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) ||
        relative.Contains(".local.", StringComparison.OrdinalIgnoreCase) ||
        relative.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
        relative.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        relative.Contains("token.", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string[]> Commands(SortedDictionary<string, string> files, string suite)
    {
        if (suite == "coding")
        {
            if (!files.ContainsKey(AgctorCheckout.TestProject) || !files.ContainsKey(AgctorCheckout.HostProject))
                throw new InvalidOperationException("The AGCTOR Host or its integration test project is missing.");
            yield return ["dotnet", "test", "./" + AgctorCheckout.TestProject, "-f", "net10.0",
                "--filter", "FullyQualifiedName~AgctorSDK.Host.IntegrationTests.Coding|FullyQualifiedName~AgctorSDK.Host.IntegrationTests.VisualCheckTests|FullyQualifiedName~AgctorSDK.Host.IntegrationTests.SandboxTests",
                "-m:1", "-p:NuGetAudit=false", "-p:UseSharedCompilation=false"];
            yield break;
        }
        var top = files.Keys.Where(f => !f.Contains('/')).ToArray();
        var dotnet = top.Any(f => Path.GetExtension(f) is ".sln" or ".slnx" or ".csproj");
        bool Folder(string folder) => files.Keys.Any(p => p.StartsWith(folder + "/", StringComparison.Ordinal));
        if (!dotnet && files.TryGetValue("package.json", out var package))
        {
            if (suite == "test") yield return ["npm", "test"];
            else
            {
                using var manifest = JsonDocument.Parse(package);
                if (manifest.RootElement.TryGetProperty("scripts", out var scripts) && scripts.TryGetProperty("test:" + suite, out _))
                    yield return ["npm", "run", "test:" + suite];
            }
            yield break;
        }
        if (!dotnet && files.ContainsKey("go.mod"))
        {
            if (suite == "test") yield return ["go", "test", "./..."];
            yield break;
        }
        if (!dotnet && files.ContainsKey("Cargo.toml"))
        {
            if (suite == "test") yield return ["cargo", "test"];
            if (suite == "unit") yield return ["cargo", "test", "--lib"];
            if (suite == "integration")
                foreach (var path in files.Keys.Where(p => p.StartsWith("tests/") && p.EndsWith(".rs") && p.Count(c => c == '/') == 1))
                    yield return ["cargo", "test", "--test", Path.GetFileNameWithoutExtension(path)];
            yield break;
        }
        if (!dotnet && (top.Any(f => f.EndsWith(".py")) || files.ContainsKey("pyproject.toml") ||
            files.Keys.Any(p => p.StartsWith("tests/") && p.EndsWith(".py"))))
        {
            if (suite != "test")
            {
                foreach (var folder in new[] { "tests/" + suite, suite + "_tests" })
                    if (Folder(folder))
                    {
                        yield return ["python3", "-m", "unittest", "discover", "-s", folder];
                        yield break;
                    }
                if (suite == "integration" || Folder("tests/integration") || Folder("integration_tests")) yield break;
            }
            yield return ["python3", "-m", "unittest", "discover"];
            yield break;
        }
        if (dotnet && suite == "test") { yield return ["dotnet", "test"]; yield break; }
        foreach (var path in files.Keys.Where(f => f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
        {
            if (!Path.GetFileName(path).Contains("Test", StringComparison.OrdinalIgnoreCase)) continue;
            var integration = path.Contains("Integration", StringComparison.OrdinalIgnoreCase);
            if (suite == "test" || (suite == "integration") == integration) yield return ["dotnet", "test", "./" + path];
        }
    }
}
