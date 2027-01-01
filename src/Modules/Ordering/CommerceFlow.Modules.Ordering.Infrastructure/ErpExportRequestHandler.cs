using System.Data;
using System.Text.Json;
using CommerceFlow.Modules.Ordering.Application;
using Microsoft.Data.SqlClient;

namespace CommerceFlow.Modules.Ordering.Infrastructure;

// Puts a newly created order on the list of orders to send to the ERP. Nothing is sent yet.
//
// Safe to call again with the same message: OrderId is the table's primary key, so the repeat
// inserts nothing and counts as delivered. Uses its own connection, not the dispatcher's
// transaction, because a real receiver would not share one either.
public sealed class ErpExportRequestHandler(string connectionString) : IOutboxMessageHandler
{
    private const int PrimaryKeyViolation = 2627;

    public async Task HandleAsync(OutboxMessage message, CancellationToken ct)
    {
        if (message.Type != "OrderCreated")
        {
            throw new NotSupportedException($"Unknown message type '{message.Type}'.");
        }

        var order = JsonSerializer.Deserialize<OrderCreated>(message.Payload)
            ?? throw new JsonException("The payload is empty.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        using var command = new SqlCommand(
            "INSERT INTO dbo.ErpExportRequests (OrderId, MessageId) VALUES (@OrderId, @MessageId)", connection);
        command.Parameters.Add("@OrderId", SqlDbType.Int).Value = order.OrderId;
        command.Parameters.Add("@MessageId", SqlDbType.UniqueIdentifier).Value = message.MessageId;

        try
        {
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException ex) when (ex.Number == PrimaryKeyViolation)
        {
            // Already on the list: an earlier delivery of this message did the work.
        }
    }

    // "required" makes a payload without an OrderId fail instead of becoming order 0.
    private sealed record OrderCreated
    {
        public required int OrderId { get; init; }
    }
}
