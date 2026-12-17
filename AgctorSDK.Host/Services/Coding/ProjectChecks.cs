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

    public Task<SandboxResult> ExecuteAsync(SandboxApproval approval, CodingState? draft, CancellationToken ct)
    {
        var (current, job, provider, settings) = Plan(approval.Agent, approval.Project, approval.Suite, draft, ct);
        if (current != approval)
            throw new InvalidOperationException("Project, test command or sandbox policy changed. Request fresh approval.");
        return sandbox.RunAsync(provider, settings, job, approval, ct);
    }

    private (SandboxApproval? Approval, SandboxJob Job, ISandboxProvider Provider, SandboxSettings Settings)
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
        else if (suite is not ("unit" or "integration" or "test") || (agent == "Reviewer") != (draft != null))
            throw new ArgumentException("Unsupported sandbox request.");
        var (policy, provider) = sandbox.ForAgent(agent, visual != null);
        var root = workspace.Project(project);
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

        if (draft != null)
        {
            if (draft.Input.Multi || draft.Input.Project != project || draft.Disposition != "proposed" || draft.Applied)
                throw new InvalidOperationException("Select an unmerged proposal for this project.");
            CodingReviewer.Inspect(root, draft, ct);
            foreach (var change in draft.Changes)
            {
                if (Excluded(change.Path)) throw new InvalidOperationException("This draft includes a sandbox-excluded file.");
                files.TryGetValue(change.Path, out var source);
                if ((source == null ? null : SourceFiles.Hash(source)) != change.Hash)
                    throw new InvalidOperationException("The draft is stale. Retry the edit.");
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
        if (visual != null)
        {
            foreach (var change in visual.Changes)
            {
                if (Excluded(change.Path) || (change.Delete ? files.ContainsKey(change.Path) :
                    !files.TryGetValue(change.Path, out var source) || SourceFiles.Hash(source) != change.ResultHash))
                    throw new InvalidOperationException("The visual change is stale or excluded from the sandbox. Review the files again.");
            }
            browser = VisualChecks.Resolve(files, visual);
            var image = policy.Settings.Image;
            if (image == VisualBrowser.ImageName && browser.App == "dotnet")
            {
                if (!DiagramPreview.Matches(browser, visual, files))
                    throw new InvalidOperationException("For a full ASP.NET app, set a local browser image under Visual checks in Overview. It needs the .NET SDK, cached packages, Chromium and Node.js. Your test toolchain can stay unchanged.");
                (browser, files) = DiagramPreview.Create(browser, files, host?.WebRootFileProvider);
            }
        }
        string[][] commands = browser == null ? Commands(files, suite).ToArray() : [VisualBrowser.Command(browser)];
        if (commands.Length > 64) throw new InvalidOperationException("Too many test projects. Choose a smaller project.");
        var job = new SandboxJob(files, commands) { Browser = browser };
        if (commands.Length == 0) return (null, job, provider, policy.Settings);
        var description = string.Join(" && ", commands.Select(parts => string.Join(' ', parts.Select(p =>
            p.Any(c => char.IsWhiteSpace(c) || !char.IsAsciiLetterOrDigit(c) && !"./:_-".Contains(c)) ? JsonSerializer.Serialize(p) : p))));
        var fileCount = files.Count;
        if (browser != null)
        {
            files.Add(VisualBrowser.DriverPath, VisualBrowser.Driver.Value);
            var page = browser.App == "diagram" ? "Mermaid component · sample diagram" : $"{browser.App} · {browser.Directory}{browser.Entry}";
            description = $"{page} → {browser.Route} · {browser.Width}×{browser.Height}";
        }
        // Bind the approval to the actual filtered inputs, argument boundaries and provider settings.
        var fingerprint = SourceFiles.Hash(JsonSerializer.Serialize(new
        {
            policy, commands, files = files.Select(pair => new { pair.Key, Hash = SourceFiles.Hash(pair.Value) })
        }));
        var approval = new SandboxApproval(agent, project, suite, description, fingerprint, provider.Name,
            policy.Settings.Image, policy.Revision, fileCount)
        {
            Browser = browser,
            PrepareBrowser = browser != null && provider is MicrosandboxProvider && policy.Settings.Image == VisualBrowser.ImageName
        };
        return (approval, job, provider, policy.Settings);
    }

    private static bool Excluded(string relative) =>
        Path.GetFileName(relative).StartsWith("appsettings", StringComparison.OrdinalIgnoreCase) ||
        relative.Contains(".local.", StringComparison.OrdinalIgnoreCase) ||
        relative.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
        relative.Contains("secret", StringComparison.OrdinalIgnoreCase) ||
        relative.Contains("token.", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string[]> Commands(SortedDictionary<string, string> files, string suite)
    {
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
