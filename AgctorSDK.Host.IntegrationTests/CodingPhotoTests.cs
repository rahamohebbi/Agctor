using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Host.Services.Coding;
using AgctorSDK.Host.Services.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class CodingPhotoTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_root, true);

    [Fact]
    public async Task Photos_require_vision_and_reach_only_the_selected_turn_and_server()
    {
        var project = Directory.CreateDirectory(Path.Combine(_root, "demo")).FullName;
        File.WriteAllText(Path.Combine(project, "ui.cs"), "class CheckoutBanner { /* project-only-marker */ }");
        var stub = new Transport();
        using var factory = new AgctorWebApplicationFactory();
        using var app = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Agctor:Coding:Root"] = _root,
                ["Agctor:Coding:EmbeddingModel"] = ""
            }));
            builder.ConfigureServices(services =>
            {
                foreach (var name in new[] { "Coding", "OllamaDiscovery" })
                    services.AddHttpClient(name).ConfigurePrimaryHttpMessageHandler(() => stub);
            });
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agctor-Coding", "1");
        var page = await client.GetStringAsync("/Dashboard/CodeGraph");
        Assert.Contains("cc-photo-input", page);
        Assert.Contains("cc-add-photo", page);
        Assert.Contains("cc-context-panel", page);
        Assert.Contains("coding-context.js", page);
        Assert.Contains("coding-photos.js", page);
        var servers = await client.GetFromJsonAsync<OllamaSettings>("/api/ollama");
        var local = servers!.Application.ServerId;
        var server = await client.PostAsJsonAsync("/api/ollama/servers", new { name = "Vision", url = "https://gpu.example/proxy" });
        var remote = (await server.Content.ReadFromJsonAsync<OllamaServer>())!.Id;
        var tags = await client.GetFromJsonAsync<JsonElement>($"/api/ollama/servers/{remote}/models");
        Assert.Equal(new[] { "demo" }, tags.GetProperty("visionModels").Deserialize<string[]>());
        var support = await client.PostAsJsonAsync("/api/coding/vision", new OllamaChoice(remote, "demo"));
        Assert.True((await support.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("supported").GetBoolean());
        using var image = new Image<Rgb24>(3, 2, new Rgb24(150, 50, 10));
        using var png = new MemoryStream();
        using var jpg = new MemoryStream();
        image.SaveAsPng(png);
        image.SaveAsJpeg(jpg);
        byte[][] images = [png.ToArray(), jpg.ToArray()];
        var input = new CodingRequest("demo", false, "Create a page based on these photos", "demo",
            Guid.NewGuid().ToString(), remote, "auto", Images: images);

        async Task Reject(CodingRequest request, string message)
        {
            var response = await client.PostAsJsonAsync("/api/coding/runs", request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains(message, await response.Content.ReadAsStringAsync());
        }
        await Reject(input with { ServerId = local }, "cannot read photos");
        await Reject(input with { Model = "unknown" }, "Could not verify");
        await Reject(input with { Mode = "unit" }, "Use Auto");
        await Reject(input with { Images = [[1, 2, 3]] }, "photo");
        await Reject(input with { Images = Enumerable.Repeat(images[0], 5).ToArray() }, "four photos");
        await Reject(input with { Images = [new byte[2 * 1024 * 1024 + 1]] }, "2 MB");
        Assert.Empty(stub.Chats);

        async Task<string> Start(CodingRequest request, string expected = "completed")
        {
            var response = await client.PostAsJsonAsync("/api/coding/runs", request);
            response.EnsureSuccessStatusCode();
            var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
            await Wait(id, request.Images?.Length ?? 0, expected);
            return id;
        }

        async Task Wait(string id, int count, string expected)
        {
            for (var i = 0; i < 200; i++)
            {
                var result = await client.GetFromJsonAsync<JsonElement>($"/api/coding/runs/{id}?compact=true");
                var run = result.GetProperty("run");
                if (run.GetProperty("isTerminal").GetBoolean())
                {
                    Assert.Equal(expected, run.GetProperty("status").GetString());
                    Assert.Equal(count, run.GetProperty("state").GetProperty("photoCount").GetInt32());
                    return;
                }
                await Task.Delay(40);
            }
            throw new TimeoutException();
        }

        var first = await Start(input);
        Assert.Equal(first, await Start(input));
        Assert.Equal(4, stub.Chats.Count); // vision, discussion, planning, drafting
        var inspection = stub.Chats[0].Message;
        Assert.Equal(images, inspection.GetProperty("images").Deserialize<byte[][]>());
        Assert.Contains(input.Goal, inspection.GetProperty("content").GetString());
        Assert.DoesNotContain("project-only-marker", inspection.GetProperty("content").GetString());
        Assert.All(stub.Chats, chat => Assert.Equal("gpu.example", chat.Host));
        Assert.All(stub.Chats.Skip(1), chat =>
        {
            Assert.False(chat.Message.TryGetProperty("images", out _));
            var prompt = chat.Message.GetProperty("content").GetString();
            Assert.Contains("A blue banner", prompt);
            Assert.DoesNotContain(Convert.ToBase64String(images[0]), prompt);
        });
        Assert.Contains("project-only-marker", stub.Chats[1].Message.GetProperty("content").GetString());
        var graph = await client.GetFromJsonAsync<JsonElement>($"/api/coding/runs/{first}/graph");
        var edges = graph.GetProperty("graph").GetProperty("edges").EnumerateArray()
            .Select(e => (e.GetProperty("from").GetString(), e.GetProperty("to").GetString())).ToArray();
        Assert.Contains(("Human", "Tech Lead"), edges);
        Assert.Contains(("Tech Lead", "Vision"), edges);
        Assert.Contains(("Vision", "Ollama"), edges);
        Assert.Contains(("Vision", "Tech Lead"), edges);
        Assert.Contains(("Tech Lead", "Indexer"), edges);
        Assert.DoesNotContain("Director", graph.GetRawText());
        var events = graph.GetProperty("events").EnumerateArray().ToArray();
        Assert.True(Array.FindIndex(events, e => e.GetProperty("message").GetString() == "Starting Vision") <
            Array.FindIndex(events, e => e.GetProperty("message").GetString() == "Starting Indexer"));
        var compact = await client.GetFromJsonAsync<JsonElement>($"/api/coding/runs/{first}?compact=true");
        // Servers omitting counts still show a labelled estimate for the final text call.
        var usage = compact.GetProperty("run").GetProperty("state").GetProperty("usage");
        Assert.True(usage.GetProperty("estimated").GetBoolean());
        Assert.True(usage.GetProperty("promptTokens").GetInt32() > 0);
        Assert.Equal("A blue banner", compact.GetProperty("run").GetProperty("state").GetProperty("vision")
            .GetProperty("observations").GetString());
        var changed = await client.PostAsJsonAsync("/api/coding/runs", input with { Images = [images[1]] });
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        foreach (var route in new[] { "", "/runs/" + first, $"/runs/{first}/conversation?project=demo" })
            Assert.DoesNotContain(Convert.ToBase64String(images[0]), await client.GetStringAsync("/api/coding" + route));
        var photosUrl = $"/api/coding/runs/{first}/photos";
        Assert.Equal(images, await client.GetFromJsonAsync<byte[][]>(photosUrl));
        using var anonymous = app.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync(photosUrl)).StatusCode);
        var next = await Start(input with { RequestId = Guid.NewGuid().ToString(), ParentId = first, ServerId = local,
            Goal = "Explain this", Mode = "ask", Images = null });
        Assert.Equal(5, stub.Chats.Count);
        Assert.False(stub.Chats.Last().Message.TryGetProperty("images", out _));
        Assert.DoesNotContain("A blue banner", stub.Chats.Last().Message.GetProperty("content").GetString());
        Assert.DoesNotContain("\"Vision\"", await client.GetStringAsync($"/api/coding/runs/{next}/graph"));

        stub.EmptyReport = true;
        var rejected = await Start(input with { RequestId = Guid.NewGuid().ToString() }, "failed");
        Assert.Equal(8, stub.Chats.Count);
        var failed = await client.GetFromJsonAsync<JsonElement>($"/api/coding/runs/{rejected}?compact=true");
        Assert.False(failed.GetProperty("run").GetProperty("state").TryGetProperty("usage", out var missing) &&
            missing.ValueKind != JsonValueKind.Null);
        Assert.All(stub.Chats.Skip(5), chat => Assert.True(chat.Message.TryGetProperty("images", out _)));
        Assert.DoesNotContain("Starting Discussion", await client.GetStringAsync($"/api/coding/runs/{rejected}/graph"));
        stub.EmptyReport = false;
        var retry = await client.PostAsJsonAsync($"/api/coding/runs/{rejected}/retry",
            new { revision = failed.GetProperty("run").GetProperty("revision").GetInt64() });
        retry.EnsureSuccessStatusCode();
        var queued = (await retry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("run");
        Assert.Equal("Vision", queued.GetProperty("phase").GetString());
        Assert.Equal(rejected, queued.GetProperty("id").GetString());
        await Wait(rejected, images.Length, "completed");
        Assert.Equal(images, stub.Chats[8].Message.GetProperty("images").Deserialize<byte[][]>());
        Assert.Equal("gpu.example", stub.Chats[8].Host);
    }

    private sealed class Transport : HttpMessageHandler
    {
        public bool EmptyReport { get; set; }
        public List<(string Host, JsonElement Message)> Chats { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static HttpResponseMessage Ok(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/proxy/api/tags") return Ok(new { models = new[] { new { name = "demo" } } });
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (uri.AbsolutePath.EndsWith("/api/show"))
            {
                Assert.False(body.TryGetProperty("images", out _));
                if (body.GetProperty("model").GetString() == "unknown") return Ok(new { });
                return Ok(new { capabilities = uri.AbsolutePath == "/proxy/api/show"
                    ? new[] { "completion", "vision" } : new[] { "completion" } });
            }
            var user = body.GetProperty("messages")[1];
            Chats.Add((uri.Host, user));
            var properties = body.GetProperty("format").GetProperty("properties");
            object result = properties.TryGetProperty("observations", out _)
                ? new VisionReport(EmptyReport ? "" : "A blue banner", "CheckoutBanner")
                : properties.TryGetProperty("files", out _)
                ? new CodingPlan("Create a page", [new FileTask("index.html", "Create page")])
                : properties.TryGetProperty("edits", out _)
                ? new Patch([new Edit("", "<p>Demo</p>")])
                : user.GetProperty("content").GetString()!.Contains("A blue banner") ? new ChatDecision("edit", "") : new ChatDecision("answer", "Demo page");
            return Ok(new { message = new { content = JsonSerializer.Serialize(result, JsonSerializerOptions.Web) } });
        }
    }
}
