using System.Net.Http.Json;
using System.Text.Json;
using AgctorSDK.Core.Interfaces;
using AgctorSDK.Core.Messages;

namespace Agctor.A2A;

/// <summary>
/// Calls a remote A2A agent with the HttpClient it was given, so an in-process test server works.
/// Remote failures come back as text the actor turns into an error envelope. They are not thrown.
/// </summary>
public sealed class AgctorA2AClient : IAgctorA2AClient
{
    public const string HttpName = "agctor-a2a";

    private readonly HttpClient _http;

    public AgctorA2AClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient();
    }

    public async Task<AgctorRemoteCard> ResolveCardAsync(Uri agentCardUrl, CancellationToken cancellationToken = default)
    {
        var payload = await GetJsonAsync(CardUri(agentCardUrl), cancellationToken);
        var iface = payload.GetProperty("supportedInterfaces").EnumerateArray().First();
        var skills = payload.GetProperty("skills").EnumerateArray().Select(skill => new AgctorRemoteSkill
        {
            Id = skill.GetProperty("id").GetString() ?? string.Empty,
            Name = skill.GetProperty("name").GetString() ?? string.Empty,
            Description = skill.GetProperty("description").GetString() ?? string.Empty
        }).ToList();

        return new AgctorRemoteCard
        {
            Name = payload.GetProperty("name").GetString() ?? string.Empty,
            Description = payload.TryGetProperty("description", out var description) ? description.GetString() ?? string.Empty : string.Empty,
            ProtocolVersion = iface.GetProperty("protocolVersion").GetString() ?? string.Empty,
            Skills = skills
        };
    }

    public async Task<IMessageEnvelope> CallAsync(AgctorA2ACall call, CancellationToken cancellationToken = default)
    {
        var reply = await InvokeAsync(call, cancellationToken);
        var synthetic = AgctorEnvelopeBuilder.Request(call.Text, "a2a-client", "remote", Guid.NewGuid().ToString("N"));
        return reply.Ok
            ? AgctorEnvelopeBuilder.Response(reply.Text, synthetic, "remote-a2a")
            : AgctorEnvelopeBuilder.Error(synthetic, "remote-a2a", reply.Text);
    }

    public async IAsyncEnumerable<AgctorA2AStreamUpdate> StreamAsync(
        AgctorA2ACall call,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var endpoint = await ResolveEndpointAsync(call.AgentCardUrl, cancellationToken);
        using var response = await SendAsync(endpoint, "SendStreamingMessage", call, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line == null)
            {
                yield break;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }

            var json = line["data:".Length..].Trim();
            if (json.Length == 0 || json == "[DONE]")
            {
                continue;
            }

            foreach (var update in ReadUpdates(json))
            {
                yield return update;
            }
        }
    }

    /// <summary>Sends one message and returns the remote text, or a failure reason.</summary>
    internal async Task<AgctorA2AReply> InvokeAsync(AgctorA2ACall call, CancellationToken cancellationToken)
    {
        try
        {
            var endpoint = await ResolveEndpointAsync(call.AgentCardUrl, cancellationToken);
            using var response = await SendAsync(endpoint, "SendMessage", call, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return AgctorA2AReply.Fail($"Remote agent returned HTTP {(int)response.StatusCode}.");
            }

            return ReadReply(body);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return AgctorA2AReply.Fail("Remote agent timed out.");
        }
        catch (HttpRequestException ex)
        {
            return AgctorA2AReply.Fail(string.IsNullOrWhiteSpace(ex.Message) ? "Remote agent is unreachable." : ex.Message);
        }
        catch (TaskCanceledException)
        {
            return AgctorA2AReply.Fail("Remote agent timed out.");
        }
    }

    private async Task<HttpResponseMessage> SendAsync(
        Uri endpoint,
        string method,
        AgctorA2ACall call,
        HttpCompletionOption completion,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (call.Timeout is { } limit && limit > TimeSpan.Zero)
        {
            timeout.CancelAfter(limit);
        }

        var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0",
                id = "1",
                method,
                @params = new
                {
                    message = new
                    {
                        messageId = Guid.NewGuid().ToString("N"),
                        role = "ROLE_USER",
                        parts = new[] { new { text = call.Text } },
                        metadata = call.SkillId == null
                            ? null
                            : new Dictionary<string, string> { [AgctorA2AHeaders.SkillId] = call.SkillId }
                    }
                }
            })
        };
        AddTrace(message, AgctorA2AHeaders.TraceId, call.TraceId);
        AddTrace(message, AgctorA2AHeaders.TraceParent, call.TraceParent);

        try
        {
            return await _http.SendAsync(message, completion, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TaskCanceledException("Remote agent timed out.");
        }
    }

    private async Task<Uri> ResolveEndpointAsync(Uri agentCardUrl, CancellationToken cancellationToken)
    {
        try
        {
            var card = await GetJsonAsync(CardUri(agentCardUrl), cancellationToken);
            var url = card.GetProperty("supportedInterfaces").EnumerateArray().First().GetProperty("url").GetString();
            if (!string.IsNullOrWhiteSpace(url))
            {
                return new Uri(url);
            }
        }
        catch (HttpRequestException)
        {
            // Fall through to the default path on the supplied base URL.
        }

        return new Uri(agentCardUrl, "/a2a");
    }

    private async Task<JsonElement> GetJsonAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(uri, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return document.RootElement.Clone();
    }

    private static void AddTrace(HttpRequestMessage message, string name, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            message.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private static Uri CardUri(Uri agentCardUrl)
        => new(agentCardUrl, ".well-known/agent-card.json");

    private static AgctorA2AReply ReadReply(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.TryGetProperty("error", out var error))
        {
            var message = error.TryGetProperty("message", out var text) ? text.GetString() : null;
            return AgctorA2AReply.Fail(string.IsNullOrWhiteSpace(message) ? "Remote agent returned an error." : message!);
        }

        var result = root.GetProperty("result");
        if (result.TryGetProperty("message", out var messageNode))
        {
            return AgctorA2AReply.Success(ReadText(messageNode));
        }

        if (result.TryGetProperty("task", out var task))
        {
            var state = task.GetProperty("status").GetProperty("state").GetString();
            var taskText = ReadText(task);
            if (state is "TASK_STATE_FAILED" or "TASK_STATE_CANCELED" or "TASK_STATE_REJECTED")
            {
                var reason = string.IsNullOrWhiteSpace(taskText) ? $"Remote task {state}." : taskText;
                return AgctorA2AReply.Fail(reason);
            }

            return AgctorA2AReply.Success(taskText);
        }

        return AgctorA2AReply.Fail("Remote agent returned an empty result.");
    }

    private static IEnumerable<AgctorA2AStreamUpdate> ReadUpdates(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("result", out var result))
        {
            yield break;
        }

        if (result.TryGetProperty("statusUpdate", out var status))
        {
            var state = status.GetProperty("status").GetProperty("state").GetString();
            yield return new AgctorA2AStreamUpdate { State = state };
        }

        if (result.TryGetProperty("artifactUpdate", out var artifact))
        {
            yield return new AgctorA2AStreamUpdate { ArtifactText = ReadText(artifact.GetProperty("artifact")) };
        }

        if (result.TryGetProperty("task", out var task))
        {
            var state = task.GetProperty("status").GetProperty("state").GetString();
            var text = ReadText(task);
            yield return new AgctorA2AStreamUpdate { State = state, ArtifactText = string.IsNullOrEmpty(text) ? null : text };
        }
    }

    private static string ReadText(JsonElement node)
    {
        var parts = new List<string>();
        if (node.TryGetProperty("parts", out var direct))
        {
            Collect(direct, parts);
        }

        if (node.TryGetProperty("artifacts", out var artifacts))
        {
            foreach (var artifact in artifacts.EnumerateArray())
            {
                if (artifact.TryGetProperty("parts", out var artifactParts))
                {
                    Collect(artifactParts, parts);
                }
            }
        }

        if (node.TryGetProperty("status", out var status) && status.TryGetProperty("message", out var message) && message.TryGetProperty("parts", out var statusParts))
        {
            Collect(statusParts, parts);
        }

        return string.Concat(parts);
    }

    private static void Collect(JsonElement parts, List<string> into)
    {
        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("text", out var text) && text.GetString() is { } value)
            {
                into.Add(value);
            }
        }
    }
}

internal sealed record AgctorA2AReply(bool Ok, string Text)
{
    public static AgctorA2AReply Success(string text) => new(true, text);
    public static AgctorA2AReply Fail(string text) => new(false, text);
}
