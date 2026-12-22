using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Coding;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class CodingRepositoryTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Theory]
    [InlineData("check git status for Agctor project")]
    [InlineData("Please show me the Git status of the AGCTOR repository?")]
    [InlineData("git status in project AGCTOR")]
    [InlineData("What's the status of AGCTOR?")]
    public void Named_status_matches_only_the_primary_project(string text)
    {
        Assert.Equal("status", RepositoryRequest.Parse(text, false, "AGCTOR")?.Action);
        Assert.Equal("status", RepositoryRequest.Parse(text, true, "AGCTOR")?.Action);
        Assert.NotEqual("status", RepositoryRequest.Parse(text, false, "other")?.Action);
        Assert.NotEqual("status", RepositoryRequest.Parse(text + " and push", false, "AGCTOR")?.Action);
        Assert.NotEqual("status", RepositoryRequest.Parse("Explain " + text, false, "AGCTOR")?.Action);
    }

    [Theory]
    [InlineData("are there any outstanding changes in the current git branch ?", "status")]
    [InlineData("Do we have any uncommitted changes?", "status")]
    [InlineData("Please check for pending changes on this branch.", "status")]
    [InlineData("Any unpushed commits?", "status")]
    [InlineData("Is my working tree clean?", "status")]
    [InlineData("Does the current branch have any staged files?", "status")]
    [InlineData("Which files have changed in this repo?", "status")]
    [InlineData("What's the Git status ?", "status")]
    [InlineData("git status?", "status")]
    [InlineData("What branch am I on?", "status")]
    [InlineData("push to remote main", "push")]
    [InlineData("push everything to remote, don't keep anything local", "publish")]
    [InlineData("push all the changes to remote main and don't keep anything local", "publish")]
    [InlineData("git push origin main", "push")]
    [InlineData("commit and push everything", "publish")]
    [InlineData("git push --force origin main", "help")]
    [InlineData("git reset --hard", "help")]
    [InlineData("git status; rm -rf test", "help")]
    [InlineData("git checkout -b fix/ui", "create")]
    [InlineData("git add .", "stage")]
    [InlineData("push to main remote", "push")]
    public void Requests_are_scoped_to_supported_operations(string text, string expected)
    {
        Assert.Equal(expected, RepositoryRequest.Parse(text, false)?.Action);
        Assert.Null(RepositoryRequest.Parse("Explain how to push everything", false));
        Assert.Null(RepositoryRequest.Parse("Add a button for git push", false));
    }

    [Theory]
    [InlineData("How do I check for outstanding changes?")]
    [InlineData("Explain what uncommitted changes are")]
    [InlineData("Are there any outstanding changes in the current git branch? Push them.")]
    [InlineData("Show pending changes in the checkout UI")]
    [InlineData("Are there any changes on branch other?")]
    [InlineData("Is the repository clean?\ngit push")]
    public void Questions_must_identify_a_single_current_repository_action(string text)
    {
        Assert.Null(RepositoryRequest.Parse(text, false));
        Assert.Equal("help", RepositoryRequest.Parse(text, true)!.Action);
    }

    [Fact]
    public async Task Status_distinguishes_local_edits_from_commits_ahead_of_the_last_known_upstream()
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var git = await Init(project);
        var repo = new CodingRepository(project, default);
        var file = Path.Combine(project, "read me.md");
        File.WriteAllText(file, "initial");
        await git.Run("add", ".");
        await git.Run("commit", "-m", "Initial");
        await git.Run("branch", "base");
        await git.Run("branch", "--set-upstream-to=base", "main");
        File.WriteAllText(file, "committed");
        await git.Run("commit", "-am", "Local");
        var clean = await repo.Prepare(new("status"));
        Assert.Contains("Working tree clean on main", clean.Description);
        Assert.Contains("1 ahead · 0 behind (last known)", clean.Display);
        File.WriteAllText(file, "staged");
        await git.Run("add", ".");
        File.WriteAllText(file, "unstaged");
        File.WriteAllText(Path.Combine(project, "new file.md"), "new");
        var status = await repo.Prepare(new("status"));
        Assert.Contains("2 changed files on main", status.Description);
        Assert.Contains("1 staged · 1 unstaged · 1 untracked", status.Display);
        Assert.Contains("read me.md", status.Display);
        Assert.Contains("new file.md", status.Display);
        Assert.Equal("staged", await git.Run("show", ":read me.md"));
    }

    private static async Task<RepositoryGit> Init(string path)
    {
        var git = new RepositoryGit(path, CancellationToken.None);
        await git.Run("init", "-b", "main", "--template=");
        await git.Run("config", "user.name", "AGCTOR test");
        await git.Run("config", "user.email", "test@example.invalid");
        await git.Run("config", "core.hooksPath", ".git/hooks");
        await git.Run("config", "commit.gpgSign", "false");
        return git;
    }

    [Fact]
    public async Task Git_respects_approval_scope_and_rejects_unsafe_targets()
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "sample")).FullName;
        var git = await Init(project);
        var repo = new CodingRepository(project, CancellationToken.None);
        async Task Run(string command)
        {
            var request = RepositoryRequest.Parse(command, true)!;
            await repo.Execute(request, await repo.Prepare(request));
        }
        var file = Path.Combine(project, "README.md");
        File.WriteAllText(file, "first");
        await Run("commit all: First");
        await Run("create branch feature/ui");
        File.WriteAllText(file, "second");
        var extra = Path.Combine(project, "extra.md");
        File.WriteAllText(extra, "leave unstaged");
        await Run("git add README.md");
        Assert.Equal("README.md", (await git.Run("diff", "--cached", "--name-only")).Trim());
        await Run("git restore --staged README.md");
        File.Delete(extra);
        await Run("stage all");
        await Run("unstage all");
        Assert.Empty(await git.Run("diff", "--cached"));
        await Run("stage all");
        File.WriteAllText(file, "third");
        await Run("commit staged");
        Assert.Equal("second", await git.Run("show", "HEAD:README.md"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("switch branch main"));
        await Run("commit all");
        await Run("switch branch main");
        await Run("merge branch feature/ui");
        Assert.Equal("third", File.ReadAllText(file));
        File.WriteAllText(Path.Combine(project, ".env"), "not-for-git");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("stage all"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("git remote add origin ext::foo"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("git remote add origin https://secret@host/repository"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run("git push origin other"));
        Assert.Empty(await git.Run("remote"));
    }

    private const string Source = "AgctorSDK.Host/Services/Coding/CodingTeam.cs";
    private const string Before = "Plans changes";
    private const string After = "Plans source changes";

    [Fact]
    public async Task Host_comparison_detects_broken_callers_without_running_or_changing_the_draft()
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "renamed")).FullName;
        void Write(string path, string text)
        {
            var file = Path.Combine(project, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        Write("Agctor.sln", "");
        Write(AgctorCheckout.HostProject, "<Project/>");
        Write("AgctorSDK.Host/Program.cs", "Console.WriteLine(Team.Next(1));");
        const string original = "class Team { public static int Next(int count) => count + 1; }";
        Write(Source, original);
        var state = new CodingState(new("renamed", false, "Improve the coding agents", null, "id", Mode: "edit"))
        {
            Plan = new("Change the team", [new(Source, "Update the method", "edit")])
        };
        async Task<CodingReview> Compare(string before, string after)
        {
            state.Changes.Clear();
            state.Changes.Add(await new CodingFileAgent().DraftAsync(new AgentRun(), project, state,
                (_, _, _) => Task.FromResult(new Patch([new(before, after)]))));
            return HostDraftCheck.Compare(project, state, CodingReviewer.Inspect(project, state, default), default);
        }
        var invalid = await Compare("Next(", "Renamed(");
        Assert.Contains(invalid.HostErrors!, e => e.Contains("Program.cs:1") && e.Contains("CS0117"));
        var valid = await Compare("count + 1", "count + 2");
        Assert.Null(valid.HostErrors);
        Assert.Contains("No new Host C# errors", valid.Summary);
        Assert.Equal(original, File.ReadAllText(Path.Combine(project, Source)));
        var context = AgctorCheckout.Ground(project, state, new(3, 3, 0, 0, false, []), default);
        Assert.Contains(context.Hits, h => h.Path == Source && h.Excerpt.Contains("Team"));
        Assert.False(AgctorCheckout.Matches(root));
    }

    [Fact]
    public async Task Chat_can_edit_its_own_source_then_approve_and_push_exact_commit_to_bare_remote()
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "AGCTOR")).FullName;
        var file = Path.Combine(project, Source);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var git = await Init(project);
        var remote = Directory.CreateDirectory(Path.Combine(root, "review.git")).FullName;
        var bare = new RepositoryGit(remote, CancellationToken.None);
        await bare.Run("init", "--bare", "-b", "main", "--template=");
        await git.Run("remote", "add", "origin", remote);
        using var factory = new AgctorWebApplicationFactory();
        var model = new Stub();
        var sandbox = new TestSandboxProvider();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            TestSandboxProvider.Register(builder, root, sandbox);
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Coding:Root"] = root, ["Agctor:Coding:EmbeddingModel"] = ""
            }));
            builder.ConfigureServices(s => s.AddHttpClient("Coding").ConfigurePrimaryHttpMessageHandler(() => model));
        });
        var host = app.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        File.Copy(Path.Combine(host, "Services", "Coding", "CodingTeam.cs"), file);
        File.WriteAllText(Path.Combine(project, "Agctor.sln"), "");
        File.WriteAllText(Path.Combine(project, AgctorCheckout.HostProject), "<Project/>");
        Directory.CreateDirectory(Path.Combine(project, AgctorCheckout.Tests));
        File.WriteAllText(Path.Combine(project, AgctorCheckout.TestProject), "<Project/>");
        var helper = "AgctorSDK.Tools/Tools/Build/DotNetWorkspaceBuild.cs";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(project, helper))!);
        File.WriteAllText(Path.Combine(project, helper), "class Helper {}");
        await git.Run("add", "--", ".");
        await git.Run("commit", "-m", "Baseline");
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        var home = await client.GetFromJsonAsync<JsonElement>("/api/coding");
        Assert.Equal("AGCTOR", home.GetProperty("selfProject").GetString());
        Assert.False(home.TryGetProperty("runningProject", out var running) && running.ValueKind == JsonValueKind.String);
        async Task<AgentRun> Wait(string id, string status)
        {
            for (var i = 0; i < 500; i++)
            {
                var response = await client.GetFromJsonAsync<JsonElement>("/api/coding/runs/" + id);
                var run = response.GetProperty("run").Deserialize<AgentRun>(JsonSerializerOptions.Web)!;
                if (run.Status == status) return run;
                Assert.False(run.IsTerminal, run.Summary);
                await Task.Delay(40);
            }
            throw new TimeoutException(status);
        }
        async Task<AgentRun> Send(string goal, string? parent, string expected = "completed", string mode = "auto")
        {
            var response = await client.PostAsJsonAsync("/api/coding/runs",
                new CodingRequest("AGCTOR", false, goal, mode == "edit" ? "test" : null, Guid.NewGuid().ToString(), Mode: mode, ParentId: parent));
            response.EnsureSuccessStatusCode();
            return await Wait((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!, expected);
        }
        Task<HttpResponseMessage> Reply(AgentRun run, string choice) => client.PostAsJsonAsync(
            $"/api/coding/runs/{run.Id}/reply", new { run.Revision, questionId = run.Question!.Id, choice });
        foreach (var mode in new[] { "auto", "ask", "git" })
        {
            var check = await Send("check git status for Agctor project", null, mode: mode);
            Assert.Contains("Working tree clean on main", check.Summary);
            Assert.Equal("git", CodingState.Read(check).Input.Mode);
            Assert.Null(CodingState.Read(check).Context);
        }
        var draft = await Send("Clarify the Planner description in CodingTeam.cs", null, mode: "edit");
        Assert.Equal("proposed", CodingState.Read(draft).Disposition);
        Assert.DoesNotContain(After, File.ReadAllText(file));
        var draftCheck = await Send("Run AGCTOR coding tests on this draft.", draft.Id, "waiting", "draft-coding");
        Assert.Empty(sandbox.Jobs);
        Assert.Contains(AgctorCheckout.TestProject, CodingState.Read(draftCheck).Test);
        (await Reply(draftCheck, "test")).EnsureSuccessStatusCode();
        await Wait(draftCheck.Id, "completed");
        var job = Assert.Single(sandbox.Jobs);
        Assert.Contains(After, job.Files[Source]);
        Assert.Contains(helper, job.Files.Keys);
        Assert.Contains(AgctorCheckout.Host + "wwwroot/lib/dompurify/purify.min.js", job.Files.Keys);
        Assert.Contains(AgctorCheckout.Host + "wwwroot/lib/mermaid/mermaid.tiny-12.2.0.js", job.Files.Keys);
        Assert.Contains("--filter", Assert.Single(job.Commands));
        Assert.DoesNotContain(After, File.ReadAllText(file));
        (await client.PostAsJsonAsync($"/api/coding/runs/{draft.Id}/changes", new { draft.Revision, choice = "merge" })).EnsureSuccessStatusCode();
        var merged = await Wait(draft.Id, "completed");
        Assert.Contains(After, File.ReadAllText(file));
        var calls = model.Calls;
        const string question = "are there any outstanding changes in the current git branch ?";
        var saved = await Send("Run AGCTOR coding tests.", draftCheck.Id, "waiting");
        (await Reply(saved, "test")).EnsureSuccessStatusCode();
        await Wait(saved.Id, "completed");
        Assert.Equal(job.Files[Source], sandbox.Jobs.Last().Files[Source]);
        var status = await Send(question, saved.Id);
        Assert.Equal("git", CodingState.Read(status).Input.Mode);
        Assert.Contains("1 changed file on main", status.Summary);
        Assert.Contains(Source, CodingState.Read(status).Output);
        Assert.Equal(calls, model.Calls);
        var diff = await Send("git diff", status.Id);
        Assert.Contains(After, CodingState.Read(diff).Output);
        var proposed = await Send("push all the changes to remote main and don't keep anything local", diff.Id, "waiting");
        Assert.Contains("origin/main", proposed.Question!.Prompt);
        Assert.Contains(Source, CodingState.Read(proposed).Output);
        Assert.Empty(await bare.Run("branch", "--list"));
        File.AppendAllText(file, "\n// latest\n");
        (await Reply(proposed, "approve")).EnsureSuccessStatusCode();
        var refreshed = await Wait(proposed.Id, "waiting");
        Assert.NotEqual(proposed.Question.Id, refreshed.Question!.Id);
        Assert.Empty(await bare.Run("branch", "--list"));
        Assert.Equal(HttpStatusCode.Conflict, (await Reply(proposed, "approve")).StatusCode);
        (await Reply(refreshed, "approve")).EnsureSuccessStatusCode();
        var pushed = await Wait(proposed.Id, "completed");
        Assert.Contains("Pushed", pushed.Summary);
        Assert.Equal(await git.Run("rev-parse", "HEAD"), await bare.Run("rev-parse", "main"));
        Assert.Contains(After, await bare.Run("show", "main:" + Source));
        Assert.Empty(await git.Run("status", "--porcelain"));
        var clean = await Send(question, pushed.Id, mode: "ask");
        Assert.Contains("Working tree clean on main", clean.Summary);
        Assert.DoesNotContain(Source, CodingState.Read(clean).Output!);
        var noModel = await client.PostAsJsonAsync("/api/coding/runs?gitOnly=true",
            new CodingRequest("AGCTOR", false, "push all", null, Guid.NewGuid().ToString(), Mode: "ask"));
        Assert.Equal(HttpStatusCode.BadRequest, noModel.StatusCode);
        Assert.True((await noModel.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("modelRequired").GetBoolean());
        Assert.Contains("Repository", await client.GetStringAsync($"/api/coding/runs/{pushed.Id}/graph"));
        var fetch = await Send("git fetch origin", pushed.Id, "waiting");
        (await Reply(fetch, "approve")).EnsureSuccessStatusCode();
        await Wait(fetch.Id, "completed");
        var pull = await Send("git pull origin main", fetch.Id, "waiting");
        (await Reply(pull, "approve")).EnsureSuccessStatusCode();
        await Wait(pull.Id, "completed");
        var cancelled = await Send("create branch unused", pushed.Id, "waiting");
        (await Reply(cancelled, "skip")).EnsureSuccessStatusCode();
        await Wait(cancelled.Id, "completed");
        Assert.Equal("main", (await git.Run("branch", "--show-current")).Trim());
        Assert.Equal(calls, model.Calls);
    }

    private sealed class Stub : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var schema = body.GetProperty("format").GetProperty("properties");
            object result = schema.TryGetProperty("files", out _)
                ? new CodingPlan("Clarify the planner role", [new FileTask(Source, "Clarify Planner description", "edit")])
                : new Patch([new Edit(Before, After)]);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { message = new { content = JsonSerializer.Serialize(result, JsonSerializerOptions.Web) } }) };
        }
    }
}
