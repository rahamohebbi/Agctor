using AgctorSDK.Core.Adapters;
using AgctorSDK.Core.Agents;
using AgctorSDK.Core.Interfaces;
using AgctorSDK.Core.Messages;
using AgctorSDK.Core.Workflows;

namespace AgctorSDK.Host.Services.Coding;

// Local-only mailboxes prevent project source or filesystem work from reaching remote actor backends.
public sealed class CodingWorker(CodingWorkspace workspace, CodingFlow flow, ILogger<CodingWorker> logger) : BackgroundService
{
    private sealed record Turn(AgentRunLease Lease, CancellationToken Cancellation);
    private sealed class Specialist(string role, CodingFlow flow) : BaseActor("coding-" + role, role)
    {
        public override async Task<IMessageEnvelope> ReceiveAsync(IMessageEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (envelope.Payload is not Turn turn || CodingFileAgent.Mailbox(turn.Lease.Run.Phase) != ActorType)
                throw new ArgumentException("Incorrect coding mailbox.");
            using var work = CancellationTokenSource.CreateLinkedTokenSource(turn.Cancellation, cancellationToken);
            await flow.StepAsync(turn.Lease, work.Token);
            return new MessageEnvelope(turn.Lease.Run.Id);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!workspace.HasDatabase) await workspace.Signal.WaitAsync(stoppingToken);
        using var runtime = new InMemoryActorRuntime();
        await runtime.InitializeAsync(new Dictionary<string, object>(), stoppingToken);
        foreach (var role in CodingFlow.Stages.Select(CodingFileAgent.Mailbox).Distinct())
            await runtime.RegisterActorAsync(new Specialist(role, flow), stoppingToken);

        // Serialize model calls to bound GPU memory even when multiple projects are queued.
        var lifetime = TimeSpan.FromSeconds(45);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var lease = await workspace.Store.ClaimAsync(lifetime, stoppingToken);
                if (lease == null)
                {
                    await workspace.Signal.WaitAsync(TimeSpan.FromSeconds(20), stoppingToken);
                    continue;
                }
                // A photo turn queued by an earlier host has no Vision checkpoint yet.
                var run = lease.Run;
                if (run.Phase is "Index" or "Discuss" or "Plan" or "Code" &&
                    run.State.TryGetProperty("photoCount", out var count) && count.GetInt32() > 0 &&
                    !run.State.TryGetProperty("vision", out _))
                    run.Phase = "Vision";
                using var step = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var task = runtime.SendMessageAsync<string>("coding-" + CodingFileAgent.Mailbox(lease.Run.Phase), new Turn(lease, step.Token),
                    TimeSpan.FromMinutes(6), cancellationToken: step.Token);
                try
                {
                    while (!task.IsCompleted)
                    {
                        if (await Task.WhenAny(task, Task.Delay(2000, step.Token)) == task) break;
                        if (!await workspace.Store.RenewAsync(lease, lifetime, step.Token)) { step.Cancel(); break; }
                    }
                    await task;
                }
                finally { await step.CancelAsync(); }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Coding worker will resume from its last checkpoint");
                await Task.Delay(3000, stoppingToken);
            }
        }
    }
}
