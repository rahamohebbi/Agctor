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

public sealed class ProjectChecks(CodingWorkspace workspace, SandboxService sandbox) : IAgentSandbox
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
        if (suite is not ("unit" or "integration" or "test") || (agent == "Reviewer") != (draft != null))
            throw new ArgumentException("Unsupported sandbox request.");
        var (policy, provider) = sandbox.ForAgent(agent);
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

        var commands = Commands(files, suite).ToArray();
        if (commands.Length > 64) throw new InvalidOperationException("Too many test projects. Choose a smaller project.");
        var job = new SandboxJob(files, commands);
        if (commands.Length == 0) return (null, job, provider, policy.Settings);
        var description = string.Join(" && ", commands.Select(parts => string.Join(' ', parts.Select(p =>
            p.Any(c => char.IsWhiteSpace(c) || !char.IsAsciiLetterOrDigit(c) && !"./:_-".Contains(c)) ? JsonSerializer.Serialize(p) : p))));
        // Bind the approval to the actual filtered inputs, argument boundaries and provider settings.
        var fingerprint = SourceFiles.Hash(JsonSerializer.Serialize(new
        {
            policy, commands, files = files.Select(pair => new { pair.Key, Hash = SourceFiles.Hash(pair.Value) })
        }));
        var approval = new SandboxApproval(agent, project, suite, description, fingerprint, provider.Name,
            policy.Settings.Image, policy.Revision, files.Count);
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
