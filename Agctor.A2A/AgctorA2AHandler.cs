using System.Collections.Concurrent;
using System.Text.Json;
using A2A;
using AgctorSDK.Core.Interfaces;
using AgctorSDK.Core.Messages;
using AgctorSDK.Core.Utils.ActivityTracking;

namespace Agctor.A2A;

/// <summary>
/// A2A JSON-RPC handler. Each task id is the actor envelope correlation id.
/// Tasks live in the SDK in-memory store for this process only.
/// </summary>
public sealed class AgctorA2AHandler : IA2ARequestHandler
{
    private readonly AgctorA2ACatalog _catalog;
    private readonly AgctorA2AOptions _options;
    private readonly InMemoryTaskStore _tasks;
    private readonly ITimeoutSupervisor _timeouts;
    private readonly IActivityTracker? _activity;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();

    public AgctorA2AHandler(
        AgctorA2ACatalog catalog,
        AgctorA2AOptions options,
        InMemoryTaskStore tasks,
        ITimeoutSupervisor timeouts,
        IActivityTracker? activity = null)
    {
        _catalog = catalog;
        _options = options;
        _tasks = tasks;
        _timeouts = timeouts;
        _activity = activity;
    }

    public async Task<SendMessageResponse> SendMessageAsync(
        SendMessageRequest request,
        A2ARequestContext? requestContext,
        CancellationToken cancellationToken = default)
    {
        _ = requestContext;
        var task = await ExecuteAsync(request, returnImmediately: request.Configuration?.ReturnImmediately == true, stream: null, cancellationToken);
        return new SendMessageResponse { Task = task };
    }

    public async IAsyncEnumerable<StreamResponse> SendStreamingMessageAsync(
        SendMessageRequest request,
        A2ARequestContext? requestContext,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        _ = requestContext;
        var events = new List<StreamResponse>();
        await ExecuteAsync(request, returnImmediately: false, stream: events, cancellationToken);
        foreach (var item in events)
        {
            yield return item;
        }
    }

    public async Task<AgentTask> GetTaskAsync(GetTaskRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        _ = requestContext;
        var task = await _tasks.GetTaskAsync(request.Id, cancellationToken);
        if (task == null)
        {
            throw new A2AException($"Task '{request.Id}' was not found.", A2AErrorCode.TaskNotFound);
        }

        return task;
    }

    public Task<ListTasksResponse> ListTasksAsync(ListTasksRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        _ = request;
        _ = requestContext;
        _ = cancellationToken;
        throw new A2AException("ListTasks is not supported.", A2AErrorCode.UnsupportedOperation);
    }

    public async Task<AgentTask> CancelTaskAsync(CancelTaskRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        _ = requestContext;
        if (!_running.TryGetValue(request.Id, out var cts))
        {
            var existing = await _tasks.GetTaskAsync(request.Id, cancellationToken);
            if (existing == null)
            {
                throw new A2AException($"Task '{request.Id}' was not found.", A2AErrorCode.TaskNotFound);
            }

            throw new A2AException($"Task '{request.Id}' cannot be canceled.", A2AErrorCode.TaskNotCancelable);
        }

        var canceled = await LoadOrCreateAsync(request.Id, cancellationToken);
        canceled.Status = Status(TaskState.Canceled);
        await _tasks.SaveTaskAsync(request.Id, canceled, cancellationToken);
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The call already finished and released its token.
        }

        return canceled;
    }

    public IAsyncEnumerable<StreamResponse> SubscribeToTaskAsync(
        SubscribeToTaskRequest request,
        A2ARequestContext? requestContext,
        CancellationToken cancellationToken = default)
    {
        _ = request;
        _ = requestContext;
        _ = cancellationToken;
        throw new A2AException("SubscribeToTask is not supported.", A2AErrorCode.UnsupportedOperation);
    }

    public Task<TaskPushNotificationConfig> CreateTaskPushNotificationConfigAsync(TaskPushNotificationConfig config, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => throw PushUnsupported();

    public Task<TaskPushNotificationConfig> GetTaskPushNotificationConfigAsync(GetTaskPushNotificationConfigRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => throw PushUnsupported();

    public Task<ListTaskPushNotificationConfigsResponse> ListTaskPushNotificationConfigsAsync(ListTaskPushNotificationConfigsRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => throw PushUnsupported();

    public Task DeleteTaskPushNotificationConfigAsync(DeleteTaskPushNotificationConfigRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
        => throw PushUnsupported();

    public Task<AgentCard> GetExtendedAgentCardAsync(GetExtendedAgentCardRequest request, A2ARequestContext? requestContext, CancellationToken cancellationToken = default)
    {
        _ = request;
        _ = requestContext;
        _ = cancellationToken;
        throw new A2AException("Extended agent cards are not supported.", A2AErrorCode.UnsupportedOperation);
    }

    private async Task<AgentTask> ExecuteAsync(
        SendMessageRequest request,
        bool returnImmediately,
        List<StreamResponse>? stream,
        CancellationToken cancellationToken)
    {
        var skill = await SelectSkillAsync(request.Message, cancellationToken);
        var taskId = Guid.NewGuid().ToString("N");
        var contextId = Guid.NewGuid().ToString("N");
        var callCts = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None);
        _running[taskId] = callCts;

        if (returnImmediately)
        {
            var submitted = NewTask(taskId, contextId, TaskState.Submitted, artifactText: null);
            await _tasks.SaveTaskAsync(taskId, submitted, cancellationToken);
            _ = FinishInBackgroundAsync(skill, request, taskId, contextId, callCts);
            return submitted;
        }

        try
        {
            return await RunAndStoreAsync(skill, request, taskId, contextId, callCts, stream);
        }
        finally
        {
            _running.TryRemove(taskId, out _);
            callCts.Dispose();
        }
    }

    private async Task<AgentTask> RunAndStoreAsync(
        AgctorSkill skill,
        SendMessageRequest request,
        string taskId,
        string contextId,
        CancellationTokenSource callCts,
        List<StreamResponse>? stream)
    {
        void Emit(TaskState state, string? artifactText)
        {
            if (stream == null)
            {
                return;
            }

            stream.Add(new StreamResponse
            {
                StatusUpdate = new TaskStatusUpdateEvent
                {
                    TaskId = taskId,
                    ContextId = contextId,
                    Status = Status(state)
                }
            });
            if (artifactText == null)
            {
                return;
            }

            stream.Add(new StreamResponse
            {
                ArtifactUpdate = new TaskArtifactUpdateEvent
                {
                    TaskId = taskId,
                    ContextId = contextId,
                    Artifact = Artifact(artifactText)
                }
            });
        }

        Emit(TaskState.Submitted, null);
        Emit(TaskState.Working, null);

        using var budget = new CancellationTokenSource(_options.ActorTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callCts.Token, budget.Token);
        var agent = skill.Agent!;
        var text = JoinText(request.Message);
        var envelope = BuildEnvelope(agent, taskId, text);

        try
        {
            await _timeouts.RegisterTimeoutAsync(agent.Id, taskId, new AgentContext(agent.Id, agent.ActorType), linked.Token);
            var reply = await agent.ReceiveAsync(envelope, linked.Token);
            var replyText = reply.Payload?.ToString() ?? string.Empty;
            var completed = NewTask(taskId, contextId, TaskState.Completed, replyText);
            await _tasks.SaveTaskAsync(taskId, completed);
            Emit(TaskState.Completed, replyText);
            return completed;
        }
        catch (OperationCanceledException) when (callCts.IsCancellationRequested)
        {
            var canceled = NewTask(taskId, contextId, TaskState.Canceled, artifactText: null);
            await _tasks.SaveTaskAsync(taskId, canceled);
            return canceled;
        }
        catch (OperationCanceledException)
        {
            var partial = (_timeouts as AgctorA2ATimeoutSupervisor)?.GetPartial(agent.Id, taskId)?.ToString();
            var failed = NewTask(taskId, contextId, TaskState.Failed, string.IsNullOrEmpty(partial) ? null : partial);
            await _tasks.SaveTaskAsync(taskId, failed);
            return failed;
        }
        catch (Exception ex)
        {
            var failed = NewTask(taskId, contextId, TaskState.Failed, ex.Message);
            await _tasks.SaveTaskAsync(taskId, failed);
            return failed;
        }
        finally
        {
            await _timeouts.CancelTimeoutAsync(agent.Id, taskId);
            _running.TryRemove(taskId, out _);
        }
    }

    private async Task FinishInBackgroundAsync(
        AgctorSkill skill,
        SendMessageRequest request,
        string taskId,
        string contextId,
        CancellationTokenSource callCts)
    {
        try
        {
            await RunAndStoreAsync(skill, request, taskId, contextId, callCts, stream: null);
        }
        finally
        {
            callCts.Dispose();
        }
    }

    private IMessageEnvelope BuildEnvelope(IAgent agent, string taskId, string text)
    {
        var headers = new Dictionary<string, string>();
        var traceId = AgctorA2ATrace.TraceId;
        var traceParent = AgctorA2ATrace.TraceParent;
        if (_activity != null && traceId != null)
        {
            using (_activity.StartActivity("a2a.send", new Dictionary<string, string> { [AgctorA2AHeaders.TraceId] = traceId }))
            {
                _activity.PropagateContext(headers);
            }
        }

        if (traceId != null)
        {
            headers[AgctorA2AHeaders.TraceId] = traceId;
        }

        if (traceParent != null)
        {
            headers[AgctorA2AHeaders.TraceParent] = traceParent;
        }

        return AgctorEnvelopeBuilder.Request(text, "a2a", agent.Id, taskId, headers: headers);
    }

    private async Task<AgctorSkill> SelectSkillAsync(Message message, CancellationToken cancellationToken)
    {
        var skills = await _catalog.ListAsync(cancellationToken);
        var requested = ReadSkillId(message);
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var match = skills.FirstOrDefault(skill => string.Equals(skill.Id, requested, StringComparison.Ordinal));
            if (match?.Agent == null)
            {
                throw new A2AException($"Unknown skill '{requested}'.", A2AErrorCode.InvalidParams);
            }

            return match;
        }

        var root = skills.FirstOrDefault(skill => skill.Agent != null);
        if (root?.Agent == null)
        {
            throw new A2AException("No Agctor agent is registered.", A2AErrorCode.InvalidParams);
        }

        return root;
    }

    private async Task<AgentTask> LoadOrCreateAsync(string taskId, CancellationToken cancellationToken)
    {
        return await _tasks.GetTaskAsync(taskId, cancellationToken)
            ?? NewTask(taskId, Guid.NewGuid().ToString("N"), TaskState.Working, artifactText: null);
    }

    private static AgentTask NewTask(string taskId, string contextId, TaskState state, string? artifactText)
    {
        var task = new AgentTask
        {
            Id = taskId,
            ContextId = contextId,
            Status = Status(state)
        };
        if (artifactText != null)
        {
            task.Artifacts = [Artifact(artifactText)];
        }

        return task;
    }

    private static global::A2A.TaskStatus Status(TaskState state)
        => new() { State = state, Timestamp = DateTimeOffset.UtcNow };

    private static Artifact Artifact(string text)
        => new()
        {
            ArtifactId = Guid.NewGuid().ToString("N"),
            Name = "result",
            Parts = [Part.FromText(text)]
        };

    private static string JoinText(Message message)
        => string.Concat(message.Parts.Select(part => part.Text));

    private static string? ReadSkillId(Message message)
    {
        if (message.Metadata == null || !message.Metadata.TryGetValue(AgctorA2AHeaders.SkillId, out var value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static A2AException PushUnsupported()
        => new("Push notifications are not supported.", A2AErrorCode.PushNotificationNotSupported);
}
