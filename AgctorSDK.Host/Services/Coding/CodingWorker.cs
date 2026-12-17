using System.Runtime.ExceptionServices;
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
    private sealed record SpecialistReply(string Summary, ExceptionDispatchInfo? Failure = null);
    private const string LeadId = "coding-Tech Lead";
    // A cold visual run can take ten minutes to cache the image before the
    // separately bounded offline VM starts. The worker keeps renewing the lease.
    private static TimeSpan TurnTimeout(AgentRun run) =>
        TimeSpan.FromMinutes(run.Phase == "VisualCheck" && run.Reply?.Choice == "capture" ? 15 : 6);

    private sealed class TechLead(InMemoryActorRuntime runtime, CodingFlow flow) : BaseActor(LeadId, "Tech Lead")
    {
        public override async Task<IMessageEnvelope> ReceiveAsync(IMessageEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (envelope.Payload is not Turn turn) throw new ArgumentException("Expected a coding turn.");
            using var work = CancellationTokenSource.CreateLinkedTokenSource(turn.Cancellation, cancellationToken);
            await flow.StepAsync(turn.Lease, Dispatch, work.Token);
            return new MessageEnvelope(turn.Lease.Run.Id);

            async Task<string> Dispatch(CodingSpecialist member, CodingWork item)
            {
                var reply = await runtime.SendMessageAsync<SpecialistReply>("coding-" + member.Name, item,
                    TurnTimeout(turn.Lease.Run), senderId: Id, cancellationToken: work.Token);
                reply.Failure?.Throw();
                return reply.Summary;
            }
        }
    }

    private sealed class Specialist(CodingSpecialist member) : BaseActor("coding-" + member.Name, member.Name)
    {
        public override async Task<IMessageEnvelope> ReceiveAsync(IMessageEnvelope envelope, CancellationToken cancellationToken = default)
        {
            if (envelope.Payload is not CodingWork item || item.Member != member)
                throw new ArgumentException("Incorrect coding mailbox.");
            try
            {
                return new MessageEnvelope(new SpecialistReply(await member.Execute(item)));
            }
            catch (Exception ex)
            {
                // Preserve typed model validation errors so the lead can retry only the failed turn.
                return new MessageEnvelope(new SpecialistReply("", ExceptionDispatchInfo.Capture(ex)));
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!workspace.HasDatabase) await workspace.Signal.WaitAsync(stoppingToken);
        using var runtime = new InMemoryActorRuntime();
        await runtime.InitializeAsync(new Dictionary<string, object>(), stoppingToken);
        await runtime.RegisterActorAsync(new TechLead(runtime, flow), stoppingToken);
        foreach (var member in CodingTeam.Members)
            await runtime.RegisterActorAsync(new Specialist(member), stoppingToken);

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
                if (run.Phase is "RouteRag" or "Index" or "Discuss" or "Plan" or "Code" &&
                    run.State.TryGetProperty("photoCount", out var count) && count.GetInt32() > 0 &&
                    !run.State.TryGetProperty("vision", out _))
                    run.Phase = "Vision";
                using var step = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var task = runtime.SendMessageAsync<string>(LeadId, new Turn(lease, step.Token),
                    TurnTimeout(run), cancellationToken: step.Token);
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
