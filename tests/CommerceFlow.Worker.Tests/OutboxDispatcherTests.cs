using System.Collections.Concurrent;
using CommerceFlow.Database.Migrations;
using CommerceFlow.Modules.Ordering.Application;
using CommerceFlow.Modules.Ordering.Infrastructure;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MsSql;

namespace CommerceFlow.Worker.Tests;

public sealed class OutboxDatabase : IAsyncLifetime
{
    private readonly MsSqlContainer container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    public string ConnectionString => container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await container.StartAsync();
        if (!MigrationRunner.Migrate(ConnectionString))
            throw new InvalidOperationException("Migration failed.");
    }

    public async Task DisposeAsync() => await container.DisposeAsync();
}

public class OutboxDispatcherTests : IClassFixture<OutboxDatabase>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly string connectionString;

    public OutboxDispatcherTests(OutboxDatabase database)
    {
        connectionString = database.ConnectionString;
        Execute("TRUNCATE TABLE dbo.OutboxMessages");
    }

    [Fact]
    public async Task PendingMessages_AreDeliveredOldestFirst_AndOnlyOnce()
    {
        var newer = Insert(ageInMinutes: 1);
        var older = Insert(ageInMinutes: 2);
        var handler = new RecordingHandler();
        var dispatcher = new OutboxDispatcher(connectionString, handler);

        Assert.Equal(new OutboxDispatchResult(2, 0), await dispatcher.DispatchPendingAsync(default));
        Assert.Equal(new OutboxDispatchResult(0, 0), await dispatcher.DispatchPendingAsync(default));

        Assert.Equal([older, newer], handler.Received.Select(m => m.MessageId));
        Assert.All(handler.Received, m => Assert.Equal(("OrderCreated", "{}"), (m.Type, m.Payload)));
        Assert.True(Read(older).Processed);
        Assert.True(Read(newer).Processed);
    }

    [Fact]
    public async Task FailingMessage_DoesNotBlockTheOnesBehindIt()
    {
        var bad = Insert(ageInMinutes: 2);
        var good = Insert(ageInMinutes: 1);
        var handler = new RecordingHandler(m => m.MessageId == bad
            ? throw new InvalidOperationException("boom " + new string('x', 5000))
            : Task.CompletedTask);

        var result = await new OutboxDispatcher(connectionString, handler).DispatchPendingAsync(default);

        Assert.Equal(new OutboxDispatchResult(1, 1), result);
        Assert.True(Read(good).Processed);
        var row = Read(bad);
        Assert.False(row.Processed);
        Assert.Equal(1, row.FailedAttempts);
        Assert.StartsWith("InvalidOperationException: boom", row.LastError);
    }

    [Fact]
    public async Task FailingMessage_IsLeftAloneAfterMaxAttempts_ButNotDeleted()
    {
        var bad = Insert();
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("boom"));
        var dispatcher = new OutboxDispatcher(connectionString, handler);

        for (var i = 0; i < OutboxDispatcher.MaxFailedAttempts + 2; i++)
            await dispatcher.DispatchPendingAsync(default);

        Assert.Equal(OutboxDispatcher.MaxFailedAttempts, handler.Received.Count);
        Assert.Equal((false, OutboxDispatcher.MaxFailedAttempts), (Read(bad).Processed, Read(bad).FailedAttempts));
    }

    [Fact]
    public async Task SecondDispatcher_SkipsTheMessageTheFirstOneIsHandling()
    {
        var first = Insert(ageInMinutes: 2);
        var second = Insert(ageInMinutes: 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = new RecordingHandler(_ => { started.TrySetResult(); return release.Task; });
        var fast = new RecordingHandler();

        // The slow dispatcher is now inside the handler for the first message, holding its lock.
        var slowRun = new OutboxDispatcher(connectionString, slow).DispatchPendingAsync(default);
        try
        {
            await started.Task.WaitAsync(Timeout);
            await new OutboxDispatcher(connectionString, fast).DispatchPendingAsync(default).WaitAsync(Timeout);
        }
        finally
        {
            release.SetResult();
        }
        await slowRun.WaitAsync(Timeout);

        Assert.Equal([second], fast.Received.Select(m => m.MessageId));
        Assert.Equal([first], slow.Received.Select(m => m.MessageId));
        Assert.True(Read(first).Processed);
        Assert.True(Read(second).Processed);
    }

    [Fact]
    public async Task Shutdown_LeavesTheMessagePending_WithoutCountingAFailure()
    {
        var id = Insert();
        using var shutdown = new CancellationTokenSource();
        var handler = new RecordingHandler(_ =>
        {
            shutdown.Cancel();
            return Task.FromCanceled(shutdown.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new OutboxDispatcher(connectionString, handler).DispatchPendingAsync(shutdown.Token));

        Assert.Equal((false, 0), (Read(id).Processed, Read(id).FailedAttempts));
    }

    // The real worker: dependency injection, Hangfire storage and server, the registered job.
    [Fact]
    public async Task Worker_ProcessesMessagesThroughHangfire()
    {
        var id = Insert();
        using var host = WorkerHost.Create([$"--COMMERCEFLOW_DB_CONNECTION={connectionString}"]);
        await host.StartAsync();
        try
        {
            host.Services.GetRequiredService<IRecurringJobManager>().Trigger(OutboxDispatchJob.Id);

            var deadline = DateTime.UtcNow + Timeout;
            while (!Read(id).Processed && DateTime.UtcNow < deadline)
                await Task.Delay(200);
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.True(Read(id).Processed);
    }

    private Guid Insert(int ageInMinutes = 0)
    {
        var id = Guid.NewGuid();
        Execute($"""
            INSERT INTO dbo.OutboxMessages (MessageId, Type, Payload, OccurredAtUtc)
            VALUES ('{id}', 'OrderCreated', '{"{}"}', DATEADD(MINUTE, -{ageInMinutes}, SYSUTCDATETIME()))
            """);
        return id;
    }

    private (bool Processed, int FailedAttempts, string? LastError) Read(Guid id)
    {
        using var connection = new SqlConnection(connectionString);
        using var command = new SqlCommand(
            "SELECT ProcessedAtUtc, FailedAttempts, LastError FROM dbo.OutboxMessages WHERE MessageId = @Id", connection);
        command.Parameters.AddWithValue("@Id", id);
        connection.Open();
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (!reader.IsDBNull(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private void Execute(string sql)
    {
        using var connection = new SqlConnection(connectionString);
        using var command = new SqlCommand(sql, connection);
        connection.Open();
        command.ExecuteNonQuery();
    }

    private sealed class RecordingHandler(Func<OutboxMessage, Task>? behavior = null) : IOutboxMessageHandler
    {
        private readonly ConcurrentQueue<OutboxMessage> received = new();
        public IReadOnlyCollection<OutboxMessage> Received => received;

        public Task HandleAsync(OutboxMessage message, CancellationToken ct)
        {
            received.Enqueue(message);
            return behavior?.Invoke(message) ?? Task.CompletedTask;
        }
    }
}
