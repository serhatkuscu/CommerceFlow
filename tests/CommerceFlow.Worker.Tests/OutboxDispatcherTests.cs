using System.Collections.Concurrent;
using CommerceFlow.Modules.Ordering.Application;
using CommerceFlow.Modules.Ordering.Infrastructure;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;

namespace CommerceFlow.Worker.Tests;

// Hangfire keeps its storage in a static field (JobStorage.Current), so two test classes that build a
// worker in this process must not run at the same time: one would use the other's database.
[Collection("Hangfire")]
public class OutboxDispatcherTests : IClassFixture<OutboxDatabase>
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private readonly OutboxDatabase database;
    private readonly string connectionString;

    public OutboxDispatcherTests(OutboxDatabase database)
    {
        this.database = database;
        connectionString = database.ConnectionString;
        database.Clear();
    }

    [Fact]
    public async Task PendingMessages_AreDeliveredOldestFirst_AndOnlyOnce()
    {
        var newer = database.Insert(ageInMinutes: 1);
        var older = database.Insert(ageInMinutes: 2);
        var handler = new RecordingHandler();
        var dispatcher = new OutboxDispatcher(connectionString, handler);

        Assert.Equal(new OutboxDispatchResult(2, 0), await dispatcher.DispatchPendingAsync(default));
        Assert.Equal(new OutboxDispatchResult(0, 0), await dispatcher.DispatchPendingAsync(default));

        Assert.Equal([older, newer], handler.Received.Select(m => m.MessageId));
        Assert.All(handler.Received, m => Assert.Equal(("OrderCreated", "{}"), (m.Type, m.Payload)));
        Assert.True(database.Read(older).Processed);
        Assert.True(database.Read(newer).Processed);
    }

    [Fact]
    public async Task FailingMessage_DoesNotBlockTheOnesBehindIt()
    {
        var bad = database.Insert(ageInMinutes: 2);
        var good = database.Insert(ageInMinutes: 1);
        var handler = new RecordingHandler(m => m.MessageId == bad
            ? throw new InvalidOperationException("boom " + new string('x', 5000))
            : Task.CompletedTask);

        var result = await new OutboxDispatcher(connectionString, handler).DispatchPendingAsync(default);

        Assert.Equal(new OutboxDispatchResult(1, 1), result);
        Assert.True(database.Read(good).Processed);
        var row = database.Read(bad);
        Assert.False(row.Processed);
        Assert.Equal(1, row.FailedAttempts);
        Assert.StartsWith("InvalidOperationException: boom", row.LastError);
    }

    [Fact]
    public async Task FailingMessage_IsLeftAloneAfterMaxAttempts_ButNotDeleted()
    {
        var bad = database.Insert();
        var handler = new RecordingHandler(_ => throw new InvalidOperationException("boom"));
        var dispatcher = new OutboxDispatcher(connectionString, handler);

        for (var i = 0; i < OutboxDispatcher.MaxFailedAttempts + 2; i++)
            await dispatcher.DispatchPendingAsync(default);

        Assert.Equal(OutboxDispatcher.MaxFailedAttempts, handler.Received.Count);
        Assert.Equal((false, OutboxDispatcher.MaxFailedAttempts), (database.Read(bad).Processed, database.Read(bad).FailedAttempts));
    }

    [Fact]
    public async Task SecondDispatcher_SkipsTheMessageTheFirstOneIsHandling()
    {
        var first = database.Insert(ageInMinutes: 2);
        var second = database.Insert(ageInMinutes: 1);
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
        Assert.True(database.Read(first).Processed);
        Assert.True(database.Read(second).Processed);
    }

    [Fact]
    public async Task Shutdown_LeavesTheMessagePending_WithoutCountingAFailure()
    {
        var id = database.Insert();
        using var shutdown = new CancellationTokenSource();
        var handler = new RecordingHandler(_ =>
        {
            shutdown.Cancel();
            return Task.FromCanceled(shutdown.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new OutboxDispatcher(connectionString, handler).DispatchPendingAsync(shutdown.Token));

        Assert.Equal((false, 0), (database.Read(id).Processed, database.Read(id).FailedAttempts));
    }

    // The real worker: dependency injection, Hangfire storage and server, the registered job.
    [Fact]
    public async Task Worker_ProcessesMessagesThroughHangfire()
    {
        var id = database.Insert(payload: """{"OrderId":7}""");
        using var host = WorkerHost.Create([$"--COMMERCEFLOW_DB_CONNECTION={connectionString}"]);
        await host.StartAsync();
        try
        {
            host.Services.GetRequiredService<IRecurringJobManager>().Trigger(OutboxDispatchJob.Id);

            var deadline = DateTime.UtcNow + Timeout;
            while (!database.Read(id).Processed && DateTime.UtcNow < deadline)
                await Task.Delay(200);
        }
        finally
        {
            await host.StopAsync();
        }

        Assert.True(database.Read(id).Processed);
        Assert.Equal(1, database.CountExportRequests(orderId: 7));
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
