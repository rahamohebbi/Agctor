using System.Text.RegularExpressions;

namespace AgctorSDK.Host.Services.Coding;

// Only a whole, direct user request can reach Git. Never interpret model output,
// file contents, retrieved text, or an earlier turn as commands.
internal sealed record RepositoryRequest(string Action, string? Branch = null, string Remote = "origin",
    string? Message = null, string? Url = null, string? File = null)
{
    internal const string Help = """
        Git works on the primary project. Try one of these requests.

        git status · git diff · git log · git branches · git remotes
        create branch feature/name · switch branch main · merge branch feature/name
        stage all · git add path/to/file · unstage all · unstage path/to/file
        commit staged · commit all · commit all: Short message
        fetch origin · pull origin main · push to remote main · commit and push everything
        git init · git remote add origin https://host/owner/repo.git

        Push sends committed work. Use “push everything” to include saved file changes.
        Pull and merge are fast-forward only. Changes and network access require approval.
        """;

    internal bool ReadOnly => Action is "help" or "status" or "diff" or "log" or "branches" or "remotes";
    internal bool Commits => Action is "commit" or "commit-all" or "publish";
    internal bool Pushes => Action is "push" or "publish";
    internal bool Stages => Action is "stage" or "commit-all" or "publish";

    // Match the complete question. Never broaden the grammar for writes, or
    // turn a tutorial, a quoted example or a compound request into a command.
    private static bool AsksForStatus(string text)
    {
        const string scope = @"(?:the |my |our |this )?(?:current |active |local )?(?:git )?(?:branch|repo(?:sitory)?|working tree|working directory|project)";
        const string question = @"(?:are there|is there|do (?:we|i) have|does " + scope + @" have|what are|list|show(?: me)?|check(?: for)?) ";
        const string changes = @"(?:outstanding|pending|local|uncommitted|unstaged|staged|untracked|modified|unpushed) (?:git )?(?:changes?|files?|commits?)";
        const string location = @" (?:on|in|for|to) " + scope;
        const string prompts = @"(?:(?:check|show(?: me)?|what is|what's) )?(?:the |my )?";
        var normalized = string.Join(' ', text.TrimEnd(' ', '?', '.', '!').Split(' ', StringSplitOptions.RemoveEmptyEntries));
        bool Matches(string pattern) => Regex.IsMatch(normalized, @"\A(?:" + pattern + @")\z", RegexOptions.NonBacktracking);

        return Matches(prompts + @"(?:(?:current )?(?:git|repo(?:sitory)?|branch) status|status of " + scope + ")")
            || Matches("(?:" + question + @")?(?:any |the |my )?" + changes + "(?:" + location + ")?")
            || Matches(question + @"(?:any |the )?(?:changes|changed files)" + location)
            || Matches(@"is " + scope + @" (?:clean|dirty|up to date)")
            || Matches(@"(?:what|which) (?:git )?branch (?:am i|are we) on")
            || Matches(@"(?:what|which) files (?:have changed|are (?:modified|staged|untracked|uncommitted))(?:" + location + ")?")
            || Matches(@"have (?:we|i) (?:already )?(?:committed|pushed) everything|is everything (?:committed|pushed)|is there anything (?:left )?to (?:commit|push)");
    }

    internal static RepositoryRequest? Parse(string goal, bool explicitGit, string? primary = null)
    {
        var text = goal.Trim();
        if (!text.EndsWith(" .", StringComparison.Ordinal)) text = text.TrimEnd('.', '!');
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        text = Regex.Replace(text, @"^(?:please |can you |could you |let'?s )+", "", options);
        // A named status question is read-only. Never use the captured name to select a folder.
        if (primary != null && text.Length <= 500 && !text.Any(char.IsControl))
        {
            var question = string.Join(' ', text.TrimEnd(' ', '?', '.', '!').Split(' ', StringSplitOptions.RemoveEmptyEntries));
            var named = Regex.Match(question,
                @"\A(?:(?:check|show(?: me)?|what is|what's|get) )?(?:the )?(?:git status|repo status|status) (?:for|of|in|on) (?:the )?(?<name>.+)\z",
                options | RegexOptions.NonBacktracking);
            if (named.Success)
            {
                var requested = named.Groups["name"].Value;
                foreach (var kind in new[] { "", " project", " repo", " repository" })
                    if (requested.Equals(primary + kind, StringComparison.OrdinalIgnoreCase) ||
                        requested.Equals(kind.TrimStart() + " " + primary, StringComparison.OrdinalIgnoreCase))
                        return new("status");
            }
        }
        bool command = Regex.IsMatch(text, @"^/?git(?:\s|$)", options);
        if (command) text = Regex.Replace(text, @"^/?git\s*", "", options);
        if (text.Length > 500 || text.Any(char.IsControl)) return command || explicitGit ? new("help") : null;
        var lower = text.ToLowerInvariant();
        if (AsksForStatus(lower) || (command || explicitGit) && lower.TrimEnd(' ', '?') == "status") return new("status");
        switch (lower)
        {
            case "show changes": return new("status");
            case "diff": case "show diff": case "show git diff": return new("diff");
            case "log" when command || explicitGit:
            case "show recent commits": case "recent commits": case "show git history": return new("log");
            case "branch" when command || explicitGit:
            case "branches": case "list branches": case "show branches": return new("branches");
            case "remote": case "remotes": case "list remotes": case "remote -v": return new("remotes");
            case "init" when command || explicitGit:
            case "initialize git": case "initialize repository": return new("init");
            case "stage all": case "stage changes": case "add .": case "add -a": return new("stage");
            case "unstage all": case "unstage changes": return new("unstage");
        }

        Match Match(string pattern) => Regex.Match(text, @"\A" + pattern + @"\z", options, TimeSpan.FromMilliseconds(100));
        const string name = @"([a-z0-9][a-z0-9_./-]{0,99})";
        var stage = Match(command || explicitGit ? @"(add|stage|unstage|restore --staged) (?:-- )?([a-z0-9_][a-z0-9_./ -]*)"
            : @"(stage|unstage) ([a-z0-9_][a-z0-9_./ -]*)");
        if (stage.Success) return new(stage.Groups[1].Value.ToLowerInvariant() is "add" or "stage" ? "stage" : "unstage",
            File: stage.Groups[2].Value);
        var branch = Match(@"(?:create (?:a )?(?:new )?branch(?: named)?|switch -c|checkout -b|branch) " + name);
        if (branch.Success) return new("create", branch.Groups[1].Value);
        branch = Match(@"(?:switch(?: to)?(?: branch)?|checkout) " + name);
        if (branch.Success) return new("switch", branch.Groups[1].Value);
        branch = Match(command || explicitGit ? @"merge (?:branch )?" + name : @"merge branch " + name);
        if (branch.Success) return new("merge", branch.Groups[1].Value);

        var remote = Match(@"(?:remote add|add remote) " + name + @" (\S+)");
        if (remote.Success) return new("add-remote", Remote: remote.Groups[1].Value, Url: remote.Groups[2].Value);
        var fetch = Match(@"fetch(?: " + name + ")?");
        if (fetch.Success && (command || explicitGit || lower is "fetch" or "fetch origin"))
            return new("fetch", Remote: fetch.Groups[1].Success ? fetch.Groups[1].Value : "origin");

        var commit = Match("""commit(?: (all|everything|staged|changes|all changes))?(?:: (.{1,180})| -m "([^"]{1,180})")?""");
        if (commit.Success)
            return new(commit.Groups[1].Value.ToLowerInvariant() is "all" or "everything" or "changes" or "all changes"
                ? "commit-all" : "commit", Message: commit.Groups[2].Success ? commit.Groups[2].Value : commit.Groups[3].Value);
        text = Regex.Replace(text, @"[., ]+ *(?:and )?don'?t keep (?:anything|any changes) local(?:ly)?$", "", options);
        text = Regex.Replace(text, @"\b(to )?main remote$", "to remote main", options);
        var transfer = Match(@"(commit and push|commit & push|push|pull)(?: (everything|all(?: (?:the |my )?(?:local )?changes)?|(?:the |my )?(?:local )?changes|code|commits))?(?: to| from)?(?: (?:the )?remote)?(?: " + name + @")?(?: " + name + @")?");
        if (transfer.Success)
        {
            var verb = transfer.Groups[1].Value.ToLowerInvariant();
            var scope = transfer.Groups[2].Value.ToLowerInvariant();
            var first = transfer.Groups[3].Value;
            var second = transfer.Groups[4].Value;
            var op = verb == "pull" ? "pull" : verb == "push" && scope is "" or "code" or "commits" ? "push" : "publish";
            return new(op, second != "" ? second : first is "" or "origin" ? null : first,
                second != "" ? first : "origin");
        }
        return command || explicitGit || Regex.IsMatch(lower, @"^(commit|push|pull|stage|unstage) (?:all|everything|to|origin|--|-f)\b") ? new("help") : null;
    }
}
