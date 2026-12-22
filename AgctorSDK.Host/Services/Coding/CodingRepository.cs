using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AgctorSDK.CodeGraph.Workspace;

namespace AgctorSDK.Host.Services.Coding;

internal sealed partial class CodingWork
{
    internal async Task<string> Repository()
    {
        var request = RepositoryRequest.Parse(state.Input.Goal, true, state.Input.Project)!;
        var approved = Run.Reply?.Choice == "approve";
        if (Run.Reply != null && !approved)
        {
            Run.Status = "completed";
            Run.Question = null;
            Run.Reply = null;
            state.Output = null;
            return "Git request skipped.";
        }
        if (request.Action == "help")
        {
            state.Output = RepositoryRequest.Help;
            Run.Status = "completed";
            return "Available Git actions";
        }
        if (state.Input.Create || state.PhotoCount != 0 || state.Input.Mode != "git")
            throw new InvalidOperationException("Use Git with an existing primary project and no attachments.");

        var repo = new CodingRepository(root, ct);
        var plan = await repo.Prepare(request);
        state.Output = plan.Display;
        if (request.ReadOnly)
        {
            Run.Status = "completed";
            return request.Action == "status" ? plan.Description : $"{state.Input.Project} · Git {request.Action}";
        }
        if (!approved || state.GitFingerprint != plan.Fingerprint)
        {
            Run.Reply = null;
            state.GitFingerprint = plan.Fingerprint;
            Run.Status = "waiting";
            Run.Question = new(Guid.NewGuid().ToString("N"), "git",
                $"{plan.Description} Only approve trusted projects. Git runs on this computer and can use local hooks and saved credentials.",
                [new("approve", plan.Button), new("skip", "Cancel")], false);
            return approved ? "Repository changed. Review the updated Git request." : "Review the Git request.";
        }
        // If the host exits during a commit or network call, a reclaimed lease
        // must request a fresh decision, never repeat the approved operation.
        workspace.Store.ConsumeReply(lease, Run.Reply!.QuestionId, ct);
        Run.Question = null;
        Run.Reply = null;
        state.Output = null;
        state.GitFingerprint = null;
        var result = await repo.Execute(request, plan);
        Run.Status = "completed";
        return result;
    }
}

internal sealed class CodingRepository(string root, CancellationToken ct)
{
    internal sealed record Plan(string Display, string Description = "", string Button = "",
        string Fingerprint = "", string Branch = "", string Head = "", string Message = "", string[]? Files = null, string? Destination = null);

    private readonly RepositoryGit git = new(root, ct);
    private string Project => Path.GetFileName(root);
    private string Metadata => Path.Combine(root, ".git");
    private static string Short(string id) => id.Length >= 10 ? id[..10] : "no commits";
    private async Task<string> Head() => (await git.Run("rev-parse", "--revs-only", "HEAD")).Trim();

    private static void ValidateName(string name)
    {
        if (!Regex.IsMatch(name, @"\A[a-zA-Z0-9][a-zA-Z0-9._/-]{0,99}\z") || name.Contains("..") ||
            name.Split('/').Any(s => s.Length == 0 || s.StartsWith('.') || s.EndsWith('.') || s.EndsWith(".lock")) ||
            name == "HEAD") throw new InvalidOperationException("Use a simple, named Git branch or remote.");
    }

    private string Destination(string url)
    {
        // Do not print embedded credentials, transport options or URL queries.
        if (Regex.IsMatch(url, @"\A(?:https://|ssh://(?:git@)?)[a-zA-Z0-9.-]+(?::[0-9]{1,5})?/[a-zA-Z0-9._/-]+\z") ||
            Regex.IsMatch(url, @"\Agit@[a-zA-Z0-9.-]+:[a-zA-Z0-9._/-]+\z"))
            return url;
        if (Path.IsPathFullyQualified(url) && Path.GetDirectoryName(Path.GetFullPath(url)) == Path.GetDirectoryName(root) &&
            Directory.Exists(url) && !SourceFiles.Linked(url) && File.Exists(Path.Combine(url, "HEAD")) &&
            Directory.Exists(Path.Combine(url, "objects")) && !url.Any(char.IsControl))
            return Path.GetFullPath(url);
        throw new InvalidOperationException("Use a single credential-free HTTPS or SSH remote, or a sibling bare repository.");
    }

    private async Task<string> Remote(RepositoryRequest request)
    {
        if (request.Action == "add-remote") return Destination(request.Url!);
        if (!request.Pushes && request.Action is not ("pull" or "fetch")) return "";
        var urls = request.Pushes
            ? await git.Run("remote", "get-url", "--push", "--all", request.Remote)
            : await git.Run("remote", "get-url", "--all", request.Remote);
        return Destination(urls.TrimEnd('\r', '\n'));
    }

    private string SafeFile(string relative)
    {
        if (relative == ".gitignore" && !SourceFiles.Linked(Path.Combine(root, relative))) return Path.Combine(root, relative);
        try { return SourceFiles.Resolve(root, relative); }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("Git found a linked, private or unsupported file. Review it separately or ignore it before staging all changes.");
        }
    }

    private async Task<string> FileHash(string path)
    {
        if (SourceFiles.Linked(path)) throw new InvalidOperationException("Git cannot approve linked files.");
        if (!File.Exists(path)) return "missing";
        await using var stream = File.OpenRead(path);
        if (stream.Length > 32 * 1024 * 1024) throw new InvalidOperationException("A changed file is too large to review.");
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }

    private async Task<Plan> Status()
    {
        // One local snapshot gives both file state and tracking information.
        // NUL separators preserve paths containing spaces or newlines.
        var snapshot = await git.Run("status", "--porcelain=v2", "--branch", "--ahead-behind",
            "--no-renames", "--untracked-files=all", "-z");
        string? branch = null, upstream = null, tracking = null;
        var paths = new List<string>();
        int staged = 0, unstaged = 0, untracked = 0, conflicts = 0;
        foreach (var row in snapshot.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (row.StartsWith("# branch.head ", StringComparison.Ordinal)) branch = row[14..];
            else if (row.StartsWith("# branch.upstream ", StringComparison.Ordinal)) upstream = row[18..];
            else if (row.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var counts = row[12..].Split(' ');
                if (counts.Length == 2 && int.TryParse(counts[0], out var ahead) && int.TryParse(counts[1], out var behind))
                    tracking = $"{ahead} ahead · {-behind} behind";
            }
            else if (!row.StartsWith('#'))
            {
                // Porcelain v2 has 8 fields before ordinary paths and 10 before unmerged paths.
                int fields = row[0] switch { '1' => 8, 'u' => 10, '?' => 1, _ => 0 };
                var parts = row.Split(' ', fields + 1);
                if (fields == 0 || parts.Length != fields + 1)
                    throw new InvalidOperationException("Unexpected Git status. Check the repository before continuing.");
                var path = parts[^1];
                if (path.Any(char.IsControl)) path = System.Text.Json.JsonSerializer.Serialize(path);
                string label;
                if (row[0] == '?') { untracked++; label = "Untracked"; }
                else if (row[0] == 'u') { conflicts++; label = "Conflict"; }
                else
                {
                    var xy = parts[1];
                    if (xy[0] != '.') staged++;
                    if (xy[1] != '.') unstaged++;
                    label = xy[0] == '.' ? "Unstaged" : xy[1] == '.' ? "Staged" : "Staged + unstaged";
                    label += $" ({xy})";
                }
                paths.Add($"{label}  {path}");
            }
        }
        if (string.IsNullOrEmpty(branch)) throw new InvalidOperationException("Git did not report the current branch.");
        var summary = paths.Count == 0 ? $"Working tree clean on {branch}."
            : $"{paths.Count} changed {(paths.Count == 1 ? "file" : "files")} on {branch}.";
        var output = new StringBuilder();
        if (upstream != null) output.AppendLine($"{upstream} · {tracking ?? "comparison unavailable"} (last known)");
        else output.AppendLine("No upstream branch configured.");
        if (paths.Count > 0)
        {
            output.Append($"{staged} staged · {unstaged} unstaged · {untracked} untracked");
            if (conflicts > 0) output.Append($" · {conflicts} conflicted");
            output.AppendLine().AppendLine();
            foreach (var path in paths)
            {
                if (output.Length + path.Length > 15950) { output.AppendLine("… File list truncated."); break; }
                output.AppendLine(path);
            }
        }
        return new(output.ToString().TrimEnd(), summary, Branch: branch);
    }

    internal async Task<Plan> Prepare(RepositoryRequest request)
    {
        var action = request.Action;
        ValidateName(request.Remote);
        if (request.Branch != null) ValidateName(request.Branch);
        if (SourceFiles.Linked(Metadata) || File.Exists(Metadata))
            throw new InvalidOperationException("Choose a project with its own regular .git directory.");
        if (action == "init")
        {
            if (Directory.Exists(Metadata)) throw new InvalidOperationException("This project is already a Git repository.");
            return new(Project, "Initialize this project on branch main?", "Initialize Git", SourceFiles.Hash(root + "/init"));
        }
        if (!Directory.Exists(Metadata)) throw new InvalidOperationException("This project has no Git repository. Send “git init” first.");
        await git.Validate();
        if (action == "status") return await Status();
        var branch = (await git.Run("branch", "--show-current")).Trim();
        var head = await Head();
        var header = $"{Project} · {(branch == "" ? "detached" : branch)} · {Short(head)}";
        if (action is "branches" or "log" or "remotes")
        {
            var output = action switch
            {
                "branches" => await git.Run("branch", "-a", "--no-color"),
                "log" => head == "" ? "No commits yet." : await git.Run("log", "-20", "--format=%h %s"),
                _ => await git.Run("remote")
            };
            return new(header + "\n" + output.TrimEnd().TakeText(12000));
        }
        var status = await git.Run("status", "--porcelain=v1", "--no-renames", "-z", "--untracked-files=all");
        var rows = status.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var display = header + "\n" + (rows.Length == 0 ? "Working tree clean." : string.Join("\n", rows));
        if (rows.Any(s => s.Length < 4 || s.Any(char.IsControl))) throw new InvalidOperationException("Unrecognized Git path. Review the repository first.");
        var files = rows.Select(s => s[3..]).ToArray();
        if (action == "diff")
        {
            foreach (var file in files) SafeFile(file);
            var staged = await git.Run("diff", "--no-ext-diff", "--no-textconv", "--cached", "--");
            var unstaged = await git.Run("diff", "--no-ext-diff", "--no-textconv", "--");
            var patch = new StringBuilder(display);
            if (staged != "") patch.Append("\n\nStaged\n").Append(staged);
            if (unstaged != "") patch.Append("\n\nUnstaged\n").Append(unstaged);
            return new(patch.Length <= 24000 ? patch.ToString() : patch.ToString(0, 24000) + "\n… Diff truncated.");
        }
        ValidateName(branch);
        if (request.File is { } selected)
        {
            SafeFile(selected);
            if (!files.Contains(selected, StringComparer.Ordinal))
                throw new InvalidOperationException("Specify the exact changed file path from Git status.");
            rows = rows.Where(row => row[3..] == selected).ToArray();
            files = [selected];
            display = header + "\n" + rows.Single();
        }
        if (display.Length > 15000 || rows.Length > 300) throw new InvalidOperationException("Too many changes for a single Git approval.");
        if (rows.Any(s => s[..2].Contains('U') || s[..2] is "AA" or "DD") ||
            new[] { "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-merge", "rebase-apply", "sequencer" }
                .Any(name => Path.Exists(Path.Combine(Metadata, name))))
            throw new InvalidOperationException("Resolve the in-progress Git operation before continuing.");
        if ((request.Pushes || action == "pull") && request.Branch != null && request.Branch != branch)
            throw new InvalidOperationException($"Currently on {branch}. Switch to {request.Branch} before this request.");
        if (action is "switch" or "merge" or "pull" && rows.Length > 0)
            throw new InvalidOperationException("Commit or move pending changes before switching, merging or pulling.");
        if (action is "commit" or "unstage" && !rows.Any(s => s[0] is not (' ' or '?')))
            throw new InvalidOperationException("Nothing staged. Use “stage all” or “commit all” to include saved changes.");
        if ((action is "commit-all" or "stage") && files.Length == 0)
            throw new InvalidOperationException("There are no saved changes to include.");
        if ((action is "push" or "publish") && head == "" && (action == "push" || files.Length == 0))
            throw new InvalidOperationException("Create a commit before pushing.");
        var url = await Remote(request);
        var message = string.IsNullOrWhiteSpace(request.Message) ? $"Update {Project} via AGCTOR" : request.Message;
        var target = $"{request.Remote}/{branch}";
        var button = action switch
        {
            "add-remote" => $"Add {request.Remote}",
            "stage" => request.File == null ? "Stage all" : "Stage file",
            "unstage" => request.File == null ? "Unstage all" : "Unstage file",
            "create" => $"Create and switch to {request.Branch}",
            "switch" => $"Switch to {request.Branch}",
            "merge" => $"Fast-forward {branch} to {request.Branch}",
            "commit" => "Commit staged", "commit-all" => "Commit all",
            "publish" when files.Length > 0 => $"Commit all and push to {target}",
            "publish" or "push" => $"Push commits to {target}",
            "fetch" => $"Fetch {request.Remote}",
            "pull" => $"Fast-forward from {target}",
            _ => throw new InvalidOperationException("Unsupported Git action.")
        };
        if (url != "") display += "\nRemote · " + url;
        if (request.Pushes && head.Length > 0)
        {
            var tracking = "refs/remotes/" + target;
            var known = (await git.Run("rev-parse", "--revs-only", tracking)).Trim();
            var range = known.Length > 0 ? known + ".." + head : head;
            var recent = (await git.Run("log", "-8", "--format=%h %s", range, "--")).Trim();
            if (recent != "") display += (known.Length == 0 ? "\nRecent local commits" : "\nAhead of last fetch") + "\n" + recent.TakeText(1500);
        }
        if (request.Commits && files.Length > 0) display += "\nMessage · " + message;
        if (action == "push" && files.Length > 0) display += "\nSaved changes above will stay local.";
        var evidence = new StringBuilder(root).AppendLine().AppendLine(head).AppendLine(display).AppendLine(button)
            .AppendLine(await FileHash(Path.Combine(Metadata, "config")))
            .AppendLine(await git.Run("diff", "--cached", "--raw", "--no-abbrev", "--no-ext-diff", "--no-textconv", "--"));
        if (action is "switch" or "merge")
        {
            var tip = (await git.Run("rev-parse", "--verify", "refs/heads/" + request.Branch)).Trim();
            evidence.AppendLine(tip);
            display += "\nTarget · " + Short(tip);
        }
        if (request.Stages || request.Commits)
        {
            foreach (var row in rows)
            {
                if (action == "commit" && row[0] is ' ' or '?') continue;
                var file = SafeFile(row[3..]);
                if (Directory.Exists(file)) throw new InvalidOperationException("Nested repositories are excluded.");
                evidence.AppendLine(await FileHash(file));
                if (!OperatingSystem.IsWindows() && File.Exists(file)) evidence.AppendLine(File.GetUnixFileMode(file).ToString());
            }
        }
        return new(display, button + "?", button, SourceFiles.Hash(evidence.ToString()), branch, head, message, files, url);
    }

    internal async Task<string> Execute(RepositoryRequest request, Plan plan)
    {
        var files = plan.Files ?? [];
        var action = request.Action;
        var head = plan.Head;
        var committed = false;
        if (action != "init" && ((await git.Run("branch", "--show-current")).Trim() != plan.Branch || await Head() != head))
            throw new InvalidOperationException("The current branch or commit changed. Request another Git review.");
        try
        {
            if (request.Stages && files.Length > 0)
                await git.Run(["add", "-A", "--", .. files]);
            if (request.Commits && files.Length > 0)
            {
                var tree = (await git.Run("write-tree")).Trim();
                await git.Run("commit", "-m", plan.Message);
                committed = true;
                head = await Head();
                if (request.Pushes && ((await git.Run("rev-parse", "HEAD^{tree}")).Trim() != tree ||
                    (await git.Run("show", "--no-patch", "--format=%P", head)).Trim() != plan.Head ||
                    (await git.Run("branch", "--show-current")).Trim() != plan.Branch))
                    throw new InvalidOperationException("The commit differs from the approved branch, parent or staged files. Review it before pushing.");
            }
            if (request.Pushes)
            {
                if (await Remote(request) != plan.Destination)
                    throw new InvalidOperationException("The remote changed. Review the destination before pushing.");
                if (head.Length < 40) throw new InvalidOperationException("No commit available to push.");
                await git.Run("push", "--no-follow-tags", "--recurse-submodules=no", request.Remote, head + ":refs/heads/" + plan.Branch);
                return $"{Project} · Pushed {Short(head)} to {request.Remote}/{plan.Branch}.";
            }
            switch (action)
            {
                case "init": await git.Run("init", "-b", "main"); break;
                case "add-remote": await git.Run("remote", "add", request.Remote, request.Url!); break;
                case "create": await git.Run("switch", "-c", request.Branch!); break;
                case "switch": await git.Run("switch", "--no-guess", request.Branch!); break;
                case "merge": await git.Run("merge", "--ff-only", "refs/heads/" + request.Branch); break;
                case "unstage":
                    if (plan.Head == "") await git.Run("rm", "-r", "--cached", "--", request.File ?? ".");
                    else await git.Run("restore", "--staged", "--", request.File ?? ".");
                    break;
                case "fetch":
                    await git.Run("fetch", "--no-recurse-submodules", request.Remote, "refs/heads/*:refs/remotes/" + request.Remote + "/*");
                    break;
                case "pull":
                    await git.Run("fetch", "--no-recurse-submodules", request.Remote, "refs/heads/" + plan.Branch);
                    await git.Run("merge", "--ff-only", "FETCH_HEAD");
                    break;
            }
            return committed ? $"{Project} · Committed {Short(head)} on {plan.Branch}." : $"{Project} · {plan.Button} completed.";
        }
        catch (InvalidOperationException ex) when (committed)
        {
            throw new InvalidOperationException($"Committed locally ({Short(head)}). Push was not confirmed. {ex.Message}");
        }
    }
}
