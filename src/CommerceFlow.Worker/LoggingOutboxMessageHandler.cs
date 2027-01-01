using CommerceFlow.Modules.Ordering.Application;

namespace CommerceFlow.Worker;

// Placeholder until the real, idempotent consumer exists (next M4 step): it only logs.
public sealed class LoggingOutboxMessageHandler(ILogger<LoggingOutboxMessageHandler> logger) : IOutboxMessageHandler
{
    public Task HandleAsync(OutboxMessage message, CancellationToken ct)
    {
        logger.LogInformation("Outbox message {MessageId} of type {MessageType} received", message.MessageId, message.Type);
        return Task.CompletedTask;
    }
}
