using AgctorSDK.CodeGraph.Workspace;
using Xunit;

namespace AgctorSDK.CodeGraph.Tests;

public sealed class SourceIndexTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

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

    [Theory]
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
