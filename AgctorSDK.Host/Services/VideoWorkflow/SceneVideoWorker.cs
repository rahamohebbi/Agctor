using AgctorSDK.Core.Agents;
using AgctorSDK.Core.Interfaces;
using AgctorSDK.Core.Messages;
using AgctorSDK.Core.Workflows;
using AgctorSDK.Host.Services.Stage3DWorkflow;
using Microsoft.Extensions.Options;

namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>One durable claim. All role mailboxes are run-scoped (Phase C).</summary>
public sealed record SceneVideoTick(AgentRunLease Lease,
    [property: System.Text.Json.Serialization.JsonIgnore] CancellationToken StepCancellation = default)
{
    // Runtime cancellation belongs to the mailbox. A lost lease cancels only this message.
    public CancellationTokenSource Link(CancellationToken lifetime) =>
        CancellationTokenSource.CreateLinkedTokenSource(lifetime, StepCancellation);
}
public sealed record SceneVideoTickResult(string RunId);

/// <summary>
/// Run-scoped Director: only dispatches to the owning specialist or applies Director-owned decisions.
/// Holds no authoritative run state — SQLite checkpoints remain the source of truth.
/// </summary>
public sealed class SceneVideoDirectorActor(string id, string runId, IActorRuntimeAdapter runtime, SceneVideoLoop loop)
    : BaseActor(id, SceneVideoRoles.Director)
{
    public override async Task<IMessageEnvelope> ReceiveAsync(IMessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (envelope.Payload is not SceneVideoTick tick) throw new ArgumentException("Expected a workflow tick.");
        using var work = tick.Link(cancellationToken);
        work.Token.ThrowIfCancellationRequested();
        var owner = SceneVideoRoles.Owner(tick.Lease.Run);
        // Director never executes another role's StepAsync body (no Role() hat-switching).
        if (owner == SceneVideoRoles.Director)
        {
            await loop.StepAsync(tick.Lease, work.Token);
            return new MessageEnvelope(new SceneVideoTickResult(tick.Lease.Run.Id));
        }
        var target = SceneVideoWorker.ActorId(runId, owner);
        var result = await runtime.SendMessageAsync<SceneVideoTickResult>(target, tick,
            TimeSpan.FromMinutes(10), senderId: Id, cancellationToken: work.Token);
        return new MessageEnvelope(result);
    }
}

/// <summary>Run-scoped specialist mailbox for one role; only that role's StepAsync runs here.</summary>
public sealed class SceneVideoRoleActor(string id, string role, SceneVideoLoop loop) : BaseActor(id, role)
{
    public override async Task<IMessageEnvelope> ReceiveAsync(IMessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (envelope.Payload is not SceneVideoTick tick) throw new ArgumentException("Expected a workflow tick.");
        using var work = tick.Link(cancellationToken);
        work.Token.ThrowIfCancellationRequested();
        // Guard: refuse work owned by another mailbox (isolation).
        var owner = SceneVideoRoles.Owner(tick.Lease.Run);
        if (!string.Equals(owner, role, StringComparison.Ordinal))
            throw new InvalidOperationException($"{role} mailbox refused work owned by {owner}.");
        await loop.StepAsync(tick.Lease, work.Token);
        return new MessageEnvelope(new SceneVideoTickResult(tick.Lease.Run.Id));
    }
}

/// <summary>Run-scoped 3D Director hub mailbox for scene-stage-3d runs.</summary>
public sealed class SceneStage3DDirectorActor(string id, string runId, IActorRuntimeAdapter runtime, SceneStage3DLoop loop)
    : BaseActor(id, SceneStage3DRoles.Director)
{
    public override async Task<IMessageEnvelope> ReceiveAsync(IMessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (envelope.Payload is not SceneVideoTick tick) throw new ArgumentException("Expected a workflow tick.");
        using var work = tick.Link(cancellationToken);
        work.Token.ThrowIfCancellationRequested();
        var owner = SceneStage3DRoles.Owner(tick.Lease.Run);
        if (owner == SceneStage3DRoles.Director)
        {
            await loop.StepAsync(tick.Lease, work.Token);
            return new MessageEnvelope(new SceneVideoTickResult(tick.Lease.Run.Id));
        }
        var target = SceneVideoWorker.Stage3DActorId(runId, owner);
        var result = await runtime.SendMessageAsync<SceneVideoTickResult>(target, tick,
            TimeSpan.FromMinutes(10), senderId: Id, cancellationToken: work.Token);
        return new MessageEnvelope(result);
    }
}

/// <summary>Run-scoped specialist mailbox for one scene-stage-3d role.</summary>
public sealed class SceneStage3DRoleActor(string id, string role, SceneStage3DLoop loop) : BaseActor(id, role)
{
    public override async Task<IMessageEnvelope> ReceiveAsync(IMessageEnvelope envelope, CancellationToken cancellationToken = default)
    {
        if (envelope.Payload is not SceneVideoTick tick) throw new ArgumentException("Expected a workflow tick.");
        using var work = tick.Link(cancellationToken);
        work.Token.ThrowIfCancellationRequested();
        var owner = SceneStage3DRoles.Owner(tick.Lease.Run);
        if (!string.Equals(owner, role, StringComparison.Ordinal))
            throw new InvalidOperationException($"{role} mailbox refused work owned by {owner}.");
        await loop.StepAsync(tick.Lease, work.Token);
        return new MessageEnvelope(new SceneVideoTickResult(tick.Lease.Run.Id));
    }
}

public sealed class SceneVideoWorker(IAgentRunStore store, SceneVideoLoop loop, IActorRuntimeAdapter runtime,
    IOptionsMonitor<SceneVideoOptions> options, ILogger<SceneVideoWorker> log, SceneStage3DLoop? stage3dLoop = null) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, Math.Clamp(options.CurrentValue.MaxConcurrentRuns, 1, 4))
            .Select(_ => WorkAsync(stoppingToken)));

    private async Task WorkAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (options.CurrentValue.WorkerEnabled && runtime.IsInitialized)
                {
                    var lease = await store.ClaimAsync(TimeSpan.FromSeconds(60), stoppingToken, SceneVideoLoop.WaitMonitors);
                    if (lease != null) { await ExecuteLeaseAsync(lease, stoppingToken); continue; }
                }
                await Task.Delay(500, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Scene video worker will recover its durable checkpoint after the lease expires");
                await Task.Delay(1000, stoppingToken);
            }
        }
    }

    public async Task ExecuteLeaseAsync(AgentRunLease lease, CancellationToken ct)
    {
        using var step = CancellationTokenSource.CreateLinkedTokenSource(ct);
        step.CancelAfter(TimeSpan.FromMinutes(11));
        using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(step.Token);
        var claimedRevision = lease.Run.Revision;
        var renewal = RenewAsync();
        var isStage3D = string.Equals(lease.Run.Workflow, SceneStage3DScenario.WorkflowName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(lease.Run.ScenarioId, SceneStage3DScenario.ScenarioId, StringComparison.OrdinalIgnoreCase);
        var director = isStage3D && stage3dLoop != null
            ? Stage3DActorId(lease.Run.Id, SceneStage3DRoles.Director)
            : ActorId(lease.Run.Id, SceneVideoRoles.Director);
        try
        {
            if (isStage3D && stage3dLoop != null)
                await EnsureStage3DActorsAsync(lease.Run.Id, step.Token);
            else
                await EnsureRunActorsAsync(lease.Run.Id, step.Token);
            await runtime.SendMessageAsync<SceneVideoTickResult>(director, new SceneVideoTick(lease, step.Token),
                TimeSpan.FromMinutes(11), cancellationToken: step.Token);
        }
        finally
        {
            // A lost mailbox reply must not leave a detached specialist running after renewal stops.
            await step.CancelAsync();
            heartbeat.Cancel();
            try { await renewal; } catch (OperationCanceledException) { }
            if (lease.Run.IsTerminal)
            {
                if (isStage3D && stage3dLoop != null)
                    await StopStage3DActorsAsync(lease.Run.Id);
                else
                    await StopRunActorsAsync(lease.Run.Id);
            }
        }

        async Task RenewAsync()
        {
            while (!heartbeat.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), heartbeat.Token);
                try
                {
                    if (await store.RenewAsync(lease, TimeSpan.FromSeconds(60), heartbeat.Token)) continue;
                }
                catch (OperationCanceledException) when (heartbeat.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    log.LogWarning(ex, "Lease renewal failed for {RunId}. Stopping work at the last checkpoint.", lease.Run.Id);
                }
                if (lease.Run.Revision == claimedRevision) await step.CancelAsync();
                return;
            }
        }
    }

    /// <summary>Stable run-scoped actor id for a role (safe for mailbox keys).</summary>
    public static string ActorId(string runId, string role) => role switch
    {
        SceneVideoRoles.Director => "scene-director-" + runId,
        SceneVideoRoles.AudioEngineer => "scene-audio-" + runId,
        SceneVideoRoles.DialogueSupervisor => "scene-dialogue-" + runId,
        SceneVideoRoles.VoiceActor => "scene-voice-" + runId,
        SceneVideoRoles.Planner => "scene-planner-" + runId,
        SceneVideoRoles.Project => "scene-project-" + runId,
        SceneVideoRoles.Memory => "scene-memory-" + runId,
        SceneVideoRoles.Render => "scene-render-" + runId,
        SceneVideoRoles.VisualCritic => "scene-visual-" + runId,
        SceneVideoRoles.Editor => "scene-editor-" + runId,
        _ => "scene-role-" + role.Replace(' ', '-').ToLowerInvariant() + "-" + runId
    };

    // Phase B helpers kept as aliases for tests / call sites.
    internal static string DirectorId(string runId) => ActorId(runId, SceneVideoRoles.Director);
    internal static string AudioId(string runId) => ActorId(runId, SceneVideoRoles.AudioEngineer);

    private async Task EnsureRunActorsAsync(string runId, CancellationToken ct)
    {
        foreach (var role in SceneVideoRoles.Agents)
        {
            ct.ThrowIfCancellationRequested();
            var id = ActorId(runId, role);
            if (role == SceneVideoRoles.Director)
            {
                if (await runtime.GetActorAsync<SceneVideoDirectorActor>(id, ct) != null) continue;
                try { await runtime.RegisterActorAsync(new SceneVideoDirectorActor(id, runId, runtime, loop), CancellationToken.None); }
                catch (InvalidOperationException)
                {
                    if (await runtime.GetActorAsync<SceneVideoDirectorActor>(id, ct) == null) throw;
                }
                continue;
            }
            if (await runtime.GetActorAsync<SceneVideoRoleActor>(id, ct) != null) continue;
            try { await runtime.RegisterActorAsync(new SceneVideoRoleActor(id, role, loop), CancellationToken.None); }
            catch (InvalidOperationException)
            {
                if (await runtime.GetActorAsync<SceneVideoRoleActor>(id, ct) == null) throw;
            }
        }
    }

    private async Task StopRunActorsAsync(string runId)
    {
        foreach (var role in SceneVideoRoles.Agents)
            await runtime.StopActorAsync(ActorId(runId, role), CancellationToken.None);
    }

    public static string Stage3DActorId(string runId, string role) => role switch
    {
        SceneStage3DRoles.Director => "stage3d-director-" + runId,
        SceneStage3DRoles.Architect => "stage3d-architect-" + runId,
        SceneStage3DRoles.Blocking => "stage3d-blocking-" + runId,
        SceneStage3DRoles.Cinematographer => "stage3d-cinematographer-" + runId,
        SceneStage3DRoles.Render => "stage3d-render-" + runId,
        SceneStage3DRoles.VisionCritic => "stage3d-critic-" + runId,
        SceneStage3DRoles.Memory => "stage3d-memory-" + runId,
        _ => "stage3d-role-" + role.Replace(' ', '-').ToLowerInvariant() + "-" + runId
    };

    private async Task EnsureStage3DActorsAsync(string runId, CancellationToken ct)
    {
        if (stage3dLoop == null) return;
        foreach (var role in SceneStage3DRoles.Agents)
        {
            ct.ThrowIfCancellationRequested();
            var id = Stage3DActorId(runId, role);
            if (role == SceneStage3DRoles.Director)
            {
                if (await runtime.GetActorAsync<SceneStage3DDirectorActor>(id, ct) != null) continue;
                try { await runtime.RegisterActorAsync(new SceneStage3DDirectorActor(id, runId, runtime, stage3dLoop), CancellationToken.None); }
                catch (InvalidOperationException)
                {
                    if (await runtime.GetActorAsync<SceneStage3DDirectorActor>(id, ct) == null) throw;
                }
                continue;
            }
            if (await runtime.GetActorAsync<SceneStage3DRoleActor>(id, ct) != null) continue;
            try { await runtime.RegisterActorAsync(new SceneStage3DRoleActor(id, role, stage3dLoop), CancellationToken.None); }
            catch (InvalidOperationException)
            {
                if (await runtime.GetActorAsync<SceneStage3DRoleActor>(id, ct) == null) throw;
            }
        }
    }

    private async Task StopStage3DActorsAsync(string runId)
    {
        foreach (var role in SceneStage3DRoles.Agents)
            await runtime.StopActorAsync(Stage3DActorId(runId, role), CancellationToken.None);
    }
}
