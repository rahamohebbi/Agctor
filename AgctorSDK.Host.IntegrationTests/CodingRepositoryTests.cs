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
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Coding:Root"] = root, ["Agctor:Coding:EmbeddingModel"] = ""
            }));
            builder.ConfigureServices(s => s.AddHttpClient("Coding").ConfigurePrimaryHttpMessageHandler(() => model));
        });
        var host = app.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        File.Copy(Path.Combine(host, "Services", "Coding", "CodingTeam.cs"), file);
        await git.Run("add", "--", Source);
        await git.Run("commit", "-m", "Baseline");
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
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
        var draft = await Send("Clarify the Planner description in CodingTeam.cs", null, mode: "edit");
        Assert.Equal("proposed", CodingState.Read(draft).Disposition);
        Assert.DoesNotContain(After, File.ReadAllText(file));
        (await client.PostAsJsonAsync($"/api/coding/runs/{draft.Id}/changes", new { draft.Revision, choice = "merge" })).EnsureSuccessStatusCode();
        var merged = await Wait(draft.Id, "completed");
        Assert.Contains(After, File.ReadAllText(file));
        var calls = model.Calls;
        var diff = await Send("git diff", merged.Id);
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
