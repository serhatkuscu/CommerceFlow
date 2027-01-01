using System.Data;
using CommerceFlow.Modules.Ordering.Application;
using Microsoft.Data.SqlClient;

namespace CommerceFlow.Modules.Ordering.Infrastructure;

public sealed record OutboxDispatchResult(int Processed, int Failed);

// Delivers pending outbox messages, oldest first. Knows nothing about Hangfire: the worker decides
// when to call it.
//
// Each message gets its own transaction, which holds the row's update lock while the handler runs.
// A second dispatcher skips locked rows (READPAST), so it never handles the same message at the
// same time. If the process dies midway the lock disappears and the message is still pending.
public sealed class OutboxDispatcher(string connectionString, IOutboxMessageHandler handler)
{
    public const int MaxFailedAttempts = 5;
    private const int BatchSize = 100;
    private const int MaxErrorLength = 2000;

    public async Task<OutboxDispatchResult> DispatchPendingAsync(CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);

        var processed = 0;
        var failed = 0;
        foreach (var messageId in await GetPendingIdsAsync(connection, ct))
        {
            switch (await TryDispatchAsync(connection, messageId, ct))
            {
                case true: processed++; break;
                case false: failed++; break;
            }
        }

        return new OutboxDispatchResult(processed, failed);
    }

    private static async Task<List<Guid>> GetPendingIdsAsync(SqlConnection connection, CancellationToken ct)
    {
        using var command = new SqlCommand(
            """
            SELECT TOP (@BatchSize) MessageId
            FROM dbo.OutboxMessages WITH (READPAST)
            WHERE ProcessedAtUtc IS NULL AND FailedAttempts < @MaxFailedAttempts
            ORDER BY OccurredAtUtc, MessageId
            """, connection);
        command.Parameters.Add("@BatchSize", SqlDbType.Int).Value = BatchSize;
        command.Parameters.Add("@MaxFailedAttempts", SqlDbType.Int).Value = MaxFailedAttempts;

        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    // True: delivered. False: the handler failed. Null: another dispatcher has it or already finished it.
    private async Task<bool?> TryDispatchAsync(SqlConnection connection, Guid messageId, CancellationToken ct)
    {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct);

        var message = await ClaimAsync(connection, transaction, messageId, ct);
        if (message is null)
        {
            return null;
        }

        string? error = null;
        try
        {
            await handler.HandleAsync(message, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // One bad message must not block the ones behind it. A shutdown is not the message's
            // fault, so cancellation is not counted: it escapes and the transaction rolls back.
            error = $"{ex.GetType().Name}: {ex.Message}";
        }

        // No cancellation from here on: the outcome is known, so record it even during a shutdown.
        await RecordOutcomeAsync(connection, transaction, messageId, error);
        await transaction.CommitAsync(CancellationToken.None);
        return error is null;
    }

    private static async Task<OutboxMessage?> ClaimAsync(
        SqlConnection connection, SqlTransaction transaction, Guid messageId, CancellationToken ct)
    {
        // Repeats the pending check: the message may have been finished since the ids were read.
        using var command = new SqlCommand(
            """
            SELECT MessageId, Type, Payload, OccurredAtUtc
            FROM dbo.OutboxMessages WITH (UPDLOCK, ROWLOCK, READPAST)
            WHERE MessageId = @MessageId AND ProcessedAtUtc IS NULL AND FailedAttempts < @MaxFailedAttempts
            """, connection, transaction);
        command.Parameters.Add("@MessageId", SqlDbType.UniqueIdentifier).Value = messageId;
        command.Parameters.Add("@MaxFailedAttempts", SqlDbType.Int).Value = MaxFailedAttempts;

        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct)
            ? new OutboxMessage(
                reader.GetGuid(0),
                reader.GetString(1),
                reader.GetString(2),
                DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc))
            : null;
    }

    private static async Task RecordOutcomeAsync(
        SqlConnection connection, SqlTransaction transaction, Guid messageId, string? error)
    {
        using var command = new SqlCommand(
            error is null
                ? "UPDATE dbo.OutboxMessages SET ProcessedAtUtc = SYSUTCDATETIME() WHERE MessageId = @MessageId"
                : """
                  UPDATE dbo.OutboxMessages
                  SET FailedAttempts = FailedAttempts + 1, LastError = @Error
                  WHERE MessageId = @MessageId
                  """,
            connection, transaction);
        command.Parameters.Add("@MessageId", SqlDbType.UniqueIdentifier).Value = messageId;
        if (error is not null)
        {
            command.Parameters.Add("@Error", SqlDbType.NVarChar, MaxErrorLength).Value =
                error.Length <= MaxErrorLength ? error : error[..MaxErrorLength];
        }

        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }
}
