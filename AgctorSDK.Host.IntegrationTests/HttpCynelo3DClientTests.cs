using System.Net;
using System.Net.Http;
using System.Text;
using AgctorSDK.Host.Services.Stage3DWorkflow;
using Microsoft.Extensions.Options;

namespace AgctorSDK.Host.IntegrationTests;

public sealed class HttpCynelo3DClientTests
{
    [Fact]
    public void HttpError_PrefersJsonErrorBody_OverStatusPhrase()
    {
        var msg = Stage3DStepFailure.HttpError(
            "http://127.0.0.1:5090/api/stages/compile",
            500,
            "Internal Server Error",
            """{"error":"surfaceU bind failed at actionClips[2]","type":"InvalidOperationException"}""");
        Assert.Contains("surfaceU bind failed at actionClips[2]", msg);
        Assert.Contains("500", msg);
        Assert.DoesNotContain("Internal Server Error", msg);
    }

    [Fact]
    public void DirectorPrompt_KeepsCompileBody_AndDoesNotCollapseHttp500()
    {
        var ex = new HttpRequestException(
            "Cynelo3D http://127.0.0.1:5090/api/stages/compile returned 500: pitch clamp overflow",
            inner: null,
            statusCode: HttpStatusCode.InternalServerError);
        Assert.False(Stage3DStepFailure.IsUnreachable(ex));
        var prompt = Stage3DStepFailure.DirectorPrompt(ex, 3, "compile");
        Assert.Contains("pitch clamp overflow", prompt);
        Assert.Contains("The current 3D step encountered an error during compile (3/3)", prompt);
        Assert.DoesNotContain(Stage3DStepFailure.UnreachableMarker, prompt);
    }

    [Fact]
    public void DirectorPrompt_ConnectionFailure_IsUnreachable_WithExceptionText()
    {
        var ex = new HttpRequestException("Connection refused (127.0.0.1:5090)");
        Assert.True(Stage3DStepFailure.IsUnreachable(ex));
        var prompt = Stage3DStepFailure.DirectorPrompt(ex, 3, "compile");
        Assert.Contains(Stage3DStepFailure.UnreachableMarker, prompt);
        Assert.Contains("Connection refused", prompt);
    }

    [Fact]
    public async Task CompileAsync_ThrowsStatusAndJsonError_WhenCynelo3DReturns500()
    {
        var factory = new ScriptedHttpFactory(HttpStatusCode.InternalServerError,
            """{"error":"surfaceU bind failed at actionClips[2]","type":"JsonException"}""");
        var client = new HttpCynelo3DClient(factory, new StaticOptionsMonitor<Stage3DOptions>(new Stage3DOptions()));
        var doc = System.Text.Json.JsonSerializer.SerializeToElement(new { title = "Room" });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => client.CompileAsync(
            null, doc, null, null, "note", "label", null, CancellationToken.None));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        Assert.Contains("surfaceU bind failed at actionClips[2]", ex.Message);
        Assert.Contains("/api/stages/compile", ex.Message);
    }

    private sealed class ScriptedHttpFactory(HttpStatusCode status, string body) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ScriptedHandler(status, body), disposeHandler: true);

        private sealed class ScriptedHandler(HttpStatusCode status, string body) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(status)
                {
                    RequestMessage = request,
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
        }
    }

    private sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;
        public T Get(string? name) => currentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
