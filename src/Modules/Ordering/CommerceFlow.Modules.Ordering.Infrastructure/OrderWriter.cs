using System.Data;
using System.Diagnostics;
using System.Text.Json;
using CommerceFlow.Modules.Ordering.Application;
using Microsoft.Data.SqlClient;

namespace CommerceFlow.Modules.Ordering.Infrastructure;

// Calls dbo.usp_CreateOrder directly -- same technique CommerceFlow.Legacy.DAL.OrderDataAccess
// already uses (structured @Items parameter typed as dbo.OrderItemTableType, @OrderId as an
// output parameter), but with its own ADO.NET code: this project cannot reference Legacy.DAL, so
// sharing the data contract (the stored procedure, the table type) is the point, sharing the C#
// code is not. Deadlock retry (SqlException 1205) deliberately stays out of scope here -- that
// policy lives in Legacy.DAL, off-limits to reference, and re-implementing it is a separate
// concern this slice was not asked to take on.
//
// usp_CreateOrder has its own internal BEGIN/COMMIT TRANSACTION + SET XACT_ABORT ON. Running it
// inside an ambient transaction opened here is safe in SQL Server: the procedure's own COMMIT
// only decrements @@TRANCOUNT, the real commit is deferred until this outer transaction commits.
// That is what lets the OutboxMessages insert below share one atomic unit with the order itself,
// without ever modifying usp_CreateOrder (off-limits) to know the outbox exists.
public sealed class OrderWriter(string connectionString) : IOrderWriter
{
    public async Task<CreateOrderResult> CreateAsync(CreateOrderRequest request, CancellationToken ct)
    {
        var itemsTable = new DataTable();
        itemsTable.Columns.Add("ProductId", typeof(int));
        itemsTable.Columns.Add("Quantity", typeof(int));
        foreach (var line in request.Items ?? [])
        {
            itemsTable.Rows.Add(line.ProductId, line.Quantity);
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);

        using var command = new SqlCommand("dbo.usp_CreateOrder", connection, transaction)
        {
            CommandType = CommandType.StoredProcedure
        };
        command.Parameters.Add("@CustomerId", SqlDbType.Int).Value = request.CustomerId;

        var itemsParameter = command.Parameters.Add("@Items", SqlDbType.Structured);
        itemsParameter.TypeName = "dbo.OrderItemTableType";
        itemsParameter.Value = itemsTable;

        var orderIdParameter = command.Parameters.Add("@OrderId", SqlDbType.Int);
        orderIdParameter.Direction = ParameterDirection.Output;

        try
        {
            await command.ExecuteNonQueryAsync(ct);
            var orderId = (int)orderIdParameter.Value;

            await InsertOutboxMessageAsync(connection, transaction, orderId, request, ct);

            await transaction.CommitAsync(ct);
            return CreateOrderResult.Success(orderId);
        }
        catch (SqlException ex) when (ex.Number is >= 51000 and <= 51004)
        {
            await transaction.RollbackAsync(ct);

            // usp_CreateOrder already built the final, specific message (includes the relevant
            // product/customer id) -- relayed verbatim, never parsed or rewritten, exactly like
            // the legacy DAL does for the same error range.
            return CreateOrderResult.Failure(MapError(ex.Number), ex.Message);
        }
    }

    // Written in the same ambient transaction as usp_CreateOrder above: either both the order and
    // this outbox row exist, or neither does. Payload stays to only what this method actually
    // has in hand (no fabricated TotalAmount -- usp_CreateOrder computes it in SQL and never
    // returns it here); a consumer needing more detail can always re-read the order itself by id.
    private static async Task InsertOutboxMessageAsync(
        SqlConnection connection, SqlTransaction transaction, int orderId, CreateOrderRequest request, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            OrderId = orderId,
            request.CustomerId,
            Items = (request.Items ?? []).Select(line => new { line.ProductId, line.Quantity }),
        });

        using var outboxCommand = new SqlCommand(
            "INSERT INTO dbo.OutboxMessages (MessageId, Type, Payload) VALUES (@MessageId, @Type, @Payload)",
            connection, transaction);
        outboxCommand.Parameters.Add("@MessageId", SqlDbType.UniqueIdentifier).Value = Guid.NewGuid();
        outboxCommand.Parameters.Add("@Type", SqlDbType.NVarChar, 200).Value = "OrderCreated";
        outboxCommand.Parameters.Add("@Payload", SqlDbType.NVarChar, -1).Value = payload;

        await outboxCommand.ExecuteNonQueryAsync(ct);
    }

    private static OrderCreationError MapError(int sqlErrorNumber) => sqlErrorNumber switch
    {
        51000 => OrderCreationError.CustomerNotFound,
        51001 => OrderCreationError.ProductNotFound,
        51002 => OrderCreationError.InsufficientStock,
        51003 => OrderCreationError.EmptyOrder,
        51004 => OrderCreationError.InvalidQuantity,
        _ => throw new UnreachableException(),
    };
}
