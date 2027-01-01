namespace CommerceFlow.Modules.Ordering.Application;

// Delivery is at-least-once: the same MessageId can arrive again if the process dies after
// HandleAsync returns but before the message is marked as processed. Throwing means "not delivered".
public interface IOutboxMessageHandler
{
    Task HandleAsync(OutboxMessage message, CancellationToken ct);
}
