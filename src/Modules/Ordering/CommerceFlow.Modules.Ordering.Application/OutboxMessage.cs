namespace CommerceFlow.Modules.Ordering.Application;

public sealed record OutboxMessage(Guid MessageId, string Type, string Payload, DateTime OccurredAtUtc);
