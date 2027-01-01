using CommerceFlow.Modules.Ordering.Infrastructure;
using Hangfire;

namespace CommerceFlow.Worker;

public sealed class OutboxDispatchJob(OutboxDispatcher dispatcher, ILogger<OutboxDispatchJob> logger)
{
    public const string Id = "outbox-dispatch";

    // No Hangfire retries: the next run, a minute later, picks up whatever is still pending.
    // Hangfire replaces the token with one that is cancelled when the worker shuts down.
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken ct)
    {
        var result = await dispatcher.DispatchPendingAsync(ct);

        if (result.Failed > 0)
        {
            logger.LogWarning(
                "Outbox dispatch: {Processed} processed, {Failed} failed. See dbo.OutboxMessages.LastError",
                result.Processed, result.Failed);
        }
        else if (result.Processed > 0)
        {
            logger.LogInformation("Outbox dispatch: {Processed} processed", result.Processed);
        }
    }
}
