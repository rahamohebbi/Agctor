using AgctorSDK.CodeGraph.Workspace;
using Xunit;

namespace AgctorSDK.CodeGraph.Tests;

public sealed class SourceIndexTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task Saved_index_reuses_unchanged_files_after_restart_and_tracks_dependency_changes()
    {
        var cache = Path.Combine(_root, ".index");
        var app = Path.Combine(_root, "App.csproj");
        File.WriteAllText(app, """<ProjectReference Include="../Lib/Lib.csproj" />""");
        File.WriteAllText(Path.Combine(_root, "Lib.csproj"), "<Project/>");
        File.WriteAllText(Path.Combine(_root, "Empty.cs"), "");
        var code = Path.Combine(_root, "Worker.cs");
        File.WriteAllText(code, "class UniqueTerm {}");
        var first = await new SourceIndex(cache).MapAsync(_root, default);
        Assert.True(first.Persisted);
        Assert.Equal(0, first.Reused);
        Assert.Equal(4, first.Paths.Length);
        Assert.Contains(Array.IndexOf(first.Paths, "Lib.csproj"), first.Neighbors[Array.IndexOf(first.Paths, "App.csproj")]);
        var restarted = new SourceIndex(cache);
        var search = await restarted.SearchAsync(_root, "uniqueterm", default);
        Assert.Equal(4, search.Reused);
        Assert.Equal("Worker.cs", search.Hits[0].Path);
        var timestamp = File.GetLastWriteTimeUtc(code);
        File.WriteAllText(code, "class OtherToken {}");
        File.SetLastWriteTimeUtc(code, timestamp);
        File.Delete(app);
        File.Move(Path.Combine(_root, "Lib.csproj"), Path.Combine(_root, "New.csproj"));
        var map = await restarted.MapAsync(_root, default);
        Assert.Equal(1, map.Reused);
        Assert.Equal(3, map.Paths.Length);
        Assert.All(map.Neighbors, edges => Assert.Empty(edges));
        var current = await new SourceIndex(cache).SnapshotAsync(_root, default);
        Assert.Equal(3, current.Reused);
        Assert.Contains(current.Hits, hit => hit.Excerpt.Contains("OtherToken"));
        Assert.DoesNotContain(current.Hits, hit => hit.Excerpt.Contains("UniqueTerm"));
    }

    [Fact]
    public async Task Index_is_scoped_to_checkout_and_recovers_from_corrupt_or_unwritable_storage()
    {
        var cache = Path.Combine(_root, ".index");
        var a = Directory.CreateDirectory(Path.Combine(_root, "a")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(_root, "b")).FullName;
        foreach (var folder in new[] { a, b }) File.WriteAllText(Path.Combine(folder, "file.cs"), "class Shared {}");
        await new SourceIndex(cache).MapAsync(a, default);
        File.WriteAllText(Assert.Single(Directory.GetFiles(cache)), "broken");
        Assert.Equal(0, (await new SourceIndex(cache).MapAsync(a, default)).Reused);
        Assert.Equal(1, (await new SourceIndex(cache).MapAsync(a, default)).Reused);
        Assert.Equal(0, (await new SourceIndex(cache).MapAsync(b, default)).Reused);
        var offline = await new SourceIndex(Path.Combine(a, "file.cs")).MapAsync(b, default);
        Assert.False(offline.Persisted);
        Assert.Single(offline.Paths);
    }

    [Fact]
    public async Task Map_preserves_reference_direction_and_searchable_declarations_across_restarts()
    {
        var cache = Path.Combine(_root, ".index");
        File.WriteAllText(Path.Combine(_root, "Service.cs"),
            "record Service { void Compute() { /* class Bogus */ } void Compute(int value) {} }");
        File.WriteAllText(Path.Combine(_root, "Caller.cs"), "Service instance; Compute(); Bogus();");
        File.WriteAllText(Path.Combine(_root, "Notes.md"), "A class Bogus in prose");
        File.WriteAllText(Path.Combine(_root, "other.cs"), "Compute();");
        await new SourceIndex(cache).MapAsync(_root, default);
        var map = await new SourceIndex(cache).MapAsync(_root, default);
        Assert.Equal(4, map.Reused);
        var service = Array.IndexOf(map.Paths, "Service.cs");
        var caller = Array.IndexOf(map.Paths, "Caller.cs");
        Assert.Equal(new[] { "Service", "Compute()" }, map.Symbols[service]);
        Assert.Empty(map.Symbols[Array.IndexOf(map.Paths, "Notes.md")]);
        Assert.Equal(service, Assert.Single(map.References[caller]));
        Assert.Empty(map.References[service]);
        Assert.Equal(caller, Assert.Single(map.Neighbors[service]));
        Assert.Empty(map.Neighbors[Array.IndexOf(map.Paths, "other.cs")]);
    }

    [Fact]
    public async Task Shared_words_in_scripts_and_nested_members_do_not_create_spurious_file_links()
    {
        File.WriteAllText(Path.Combine(_root, "App.cs"), "class App { int Value { get; set; } }");
        File.WriteAllText(Path.Combine(_root, "Tools.cs"), "class Tools { class Value {} }");
        File.WriteAllText(Path.Combine(_root, "utils.js"), "function get() {}");
        File.WriteAllText(Path.Combine(_root, "page.js"), "get();");
        var map = await new SourceIndex().MapAsync(_root, default);
        Assert.Empty(map.Neighbors[Array.IndexOf(map.Paths, "App.cs")]);
        Assert.Contains("Value", map.Symbols[Array.IndexOf(map.Paths, "Tools.cs")]);
        Assert.Equal(Array.IndexOf(map.Paths, "utils.js"), Assert.Single(map.References[Array.IndexOf(map.Paths, "page.js")]));
    }

    [Fact]
    public async Task Map_contains_every_edge_without_per_excerpt_limits_and_no_excluded_files()
    {
        File.WriteAllText(Path.Combine(_root, "Hub.cs"), "class Hub {}");
        for (int i = 0; i < 40; i++) File.WriteAllText(Path.Combine(_root, $"Consumer{i}.cs"), "Hub value;");
        File.WriteAllText(Path.Combine(_root, "credentials.json"), "Hub");
        File.WriteAllText(Path.Combine(_root, ".env"), "Hub");
        var map = await new SourceIndex().MapAsync(_root, default);
        Assert.Equal(41, map.Paths.Length);
        var hub = Array.IndexOf(map.Paths, "Hub.cs");
        Assert.Equal(40, map.Neighbors[hub].Length);
        Assert.All(map.Neighbors[hub], i => Assert.Contains(hub, map.Neighbors[i]));
    }

    [Fact]
    public async Task Handwritten_dotnet_build_tools_are_indexed_without_build_outputs()
    {
        foreach (var file in new[] { "Sdk/Tools/Build/Tool.cs", "Sdk/Tools/Build/cache.json",
            "Sdk/Tools/Build/obj/Generated.cs", "Sdk/build/bundle.js", "build/Generated.cs", "Sdk/Tools/Build/PrivateKey.cs" })
        {
            var path = Path.Combine(_root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "class Tool {}");
        }
        var hit = Assert.Single((await new SourceIndex().SnapshotAsync(_root, default)).Hits);
        Assert.Equal("Sdk/Tools/Build/Tool.cs", hit.Path);
        Assert.True(File.Exists(SourceFiles.Resolve(_root, hit.Path)));
        Assert.Throws<ArgumentException>(() => SourceFiles.Resolve(_root, "Sdk/Tools/Build/cache.json"));
        Assert.Throws<ArgumentException>(() => SourceFiles.Resolve(_root, "../Tools/Build/Tool.cs"));
    }

    [Fact]
    public async Task Incremental_graph_tracks_nested_files_symbols_and_deletions()
    {
        var index = new SourceIndex();
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        File.WriteAllText(Path.Combine(_root, "src/cart.ts"), "export class Basket { calculateDiscount() {} }");
        File.WriteAllText(Path.Combine(_root, "checkout.ts"), "const cart = new Basket();");
        File.WriteAllText(Path.Combine(_root, "secrets.json"), "{}");
        File.WriteAllText(Path.Combine(_root, ".env"), "ignored");
        Directory.CreateDirectory(Path.Combine(_root, "node_modules"));
        File.WriteAllText(Path.Combine(_root, "node_modules/unrelated.js"), "discount");
        var first = await index.SearchAsync(_root, "calculate discount", default);
        Assert.Equal(2, first.Files);
        Assert.Equal(2, first.Vectors);
        Assert.Equal(1, first.Links);
        Assert.Equal("src/cart.ts", first.Hits[0].Path);
        Assert.Contains("checkout.ts", first.Hits[0].Related);
        Assert.Equal(2, (await index.SearchAsync(_root, "basket", default)).Reused);
        File.WriteAllText(Path.Combine(_root, "checkout.ts"), "const cart = new Wallet();");
        var next = await index.SearchAsync(_root, "Wallet", default);
        Assert.Equal(1, next.Reused);
        Assert.Equal(0, next.Links);
        File.Delete(Path.Combine(_root, "checkout.ts"));
        Assert.Single((await index.SearchAsync(_root, "Wallet", default)).Hits);
    }

    [Fact]
    public async Task Ui_search_follows_assets_and_favors_runtime_code_over_documentation()
    {
        var index = new SourceIndex();
        const string page = "Chat.cshtml";
        File.WriteAllText(Path.Combine(_root, page),
            """<script src="~/js/chat-ui.js"></script><link href="/css/view.css?v=1">""");
        Directory.CreateDirectory(Path.Combine(_root, "js"));
        Directory.CreateDirectory(Path.Combine(_root, "css"));
        File.WriteAllText(Path.Combine(_root, "js/chat-ui.js"), "toolbar.append(button('Download SVG'));");
        File.WriteAllText(Path.Combine(_root, "css/view.css"), ".toolbar { display:flex }");
        File.WriteAllText(Path.Combine(_root, "README.md"), "Toolbar button download SVG toolbar button download SVG");
        var result = await index.SearchAsync(_root, "toolbar button Download SVG", default, 6, preferUi: true);
        Assert.Equal("js/chat-ui.js", result.Hits[0].Path);
        Assert.Contains(page, result.Hits[0].Related);
        Assert.Contains("css/view.css", result.Hits.Single(h => h.Path == page).Related);
        File.WriteAllText(Path.Combine(_root, page), "no references");
        Assert.Empty((await index.SearchAsync(_root, "toolbar", default)).Hits.Single(h => h.Path == page).Related);
    }

    [Fact]
    public async Task Links_cannot_escape_the_project()
    {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateSymbolicLink(Path.Combine(_root, "loop"), _root);
        File.CreateSymbolicLink(Path.Combine(_root, "missing.cs"), Path.Combine(_root, "absent.cs"));
        Assert.Throws<ArgumentException>(() => SourceFiles.Resolve(_root, "loop/source.cs"));
        Assert.Throws<ArgumentException>(() => SourceFiles.Resolve(_root, "missing.cs"));
        Assert.Empty((await new SourceIndex().SearchAsync(_root, "anything", default)).Hits);
    }

    [Fact]
    public async Task Alternating_projects_reuse_vectors_but_validate_bytes_even_with_identical_metadata()
    {
        var index = new SourceIndex();
        var a = Directory.CreateDirectory(Path.Combine(_root, "app")).FullName;
        var b = Directory.CreateDirectory(Path.Combine(_root, "api")).FullName;
        var file = Path.Combine(a, "main.cs");
        File.WriteAllText(file, "class Alpha {}");
        File.WriteAllText(Path.Combine(b, "main.cs"), "class Bravo {}");
        var stamp = File.GetLastWriteTimeUtc(file);
        await index.SearchAsync(a, "Alpha", default);
        await index.SnapshotAsync(b, default);
        var hit = await index.SearchAsync(a, "Alpha", default);
        Assert.Equal(1, hit.Reused);
        Assert.Contains("Alpha", Assert.Single(hit.Hits).Excerpt);
        File.WriteAllText(file, "class Delta {}");
        File.SetLastWriteTimeUtc(file, stamp);
        var refreshed = await index.SnapshotAsync(a, default);
        Assert.Equal(0, refreshed.Reused);
        Assert.Equal("class Delta {}", Assert.Single(refreshed.Hits).Excerpt);
        Assert.Equal(1, (await index.SearchAsync(b, "Bravo", default)).Reused);
        File.Delete(file);
        Assert.Empty((await index.SnapshotAsync(a, default)).Hits);
    }

    [Fact]
    public async Task Least_recent_project_is_evicted_and_large_files_keep_the_best_two_chunks()
    {
        var index = new SourceIndex();
        for (int i = 0; i < 9; i++)
        {
            var root = Directory.CreateDirectory(Path.Combine(_root, $"app{i}")).FullName;
            File.WriteAllText(Path.Combine(root, "file.txt"), new string(' ', 3800) + "needle");
            var result = await index.SearchAsync(root, "needle", default);
            Assert.Equal(2, result.Hits.Length);
            Assert.Contains("needle", result.Hits[0].Excerpt);
        }
        Assert.Equal(0, (await index.SnapshotAsync(Path.Combine(_root, "app0"), default)).Reused);
    }

    [Theory]
    [InlineData("appsettings.ollama.local.json")]
    [InlineData("settings/api-key.txt")]
    [InlineData("config/tokens.json")]
    [InlineData("../outside.cs")]
    [InlineData("/tmp/file.cs")]
    [InlineData("src/../../file.cs")]
    [InlineData("src\\bad.cs")]
    [InlineData(".git/config.json")]
    [InlineData("a/.env")]
    [InlineData("C:/project/file.cs")]
    public void Rejects_unsafe_edit_targets(string path) =>
        Assert.Throws<ArgumentException>(() => SourceFiles.Resolve(_root, path));
}
