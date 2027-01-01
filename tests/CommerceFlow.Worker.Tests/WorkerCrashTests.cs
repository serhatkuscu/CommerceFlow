using System.Collections.Concurrent;
using System.Diagnostics;
using Hangfire;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace CommerceFlow.Worker.Tests;

[Collection("Hangfire")]
public class WorkerCrashTests(OutboxDatabase database) : IClassFixture<OutboxDatabase>
{
    private const int OrderId = 42;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(45);

    // Kills the real worker process at the worst moment: the order is on the ERP list, but the
    // message is not marked as processed yet.
    [Fact]
    public async Task WorkerKilledBeforeMarkingTheMessage_RedeliversIt_WithoutRepeatingTheWork()
    {
        var id = database.Insert(payload: $$"""{"OrderId":{{OrderId}}}""");

        // Never started: only used to queue a run now instead of waiting for the next minute.
        using var scheduler = WorkerHost.Create([$"--COMMERCEFLOW_DB_CONNECTION={database.ConnectionString}"]);
        var jobs = scheduler.Services.GetRequiredService<IRecurringJobManager>();

        // A shared lock on the message lets the worker claim it but blocks the UPDATE that marks it.
        await using (var connection = new SqlConnection(database.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            using var command = new SqlCommand(
                "SELECT 1 FROM dbo.OutboxMessages WITH (HOLDLOCK, ROWLOCK) WHERE MessageId = @Id", connection, transaction);
            command.Parameters.AddWithValue("@Id", id);
            await command.ExecuteScalarAsync();

            jobs.Trigger(OutboxDispatchJob.Id);
            using var doomed = new WorkerProcess(database.ConnectionString);
            await doomed.WaitUntilAsync(() => database.CountExportRequests(OrderId) == 1);
            doomed.Kill();
        }

        Assert.Equal((false, 0, null), database.Read(id));

        jobs.Trigger(OutboxDispatchJob.Id);
        using var restarted = new WorkerProcess(database.ConnectionString);
        await restarted.WaitUntilAsync(() => database.Read(id).Processed);

        Assert.Equal((true, 0, null), database.Read(id));
        Assert.Equal(1, database.CountExportRequests(OrderId));
    }

    private sealed class WorkerProcess : IDisposable
    {
        private readonly Process process;
        private readonly ConcurrentQueue<string?> output = new();

        public WorkerProcess(string connectionString)
        {
            var start = new ProcessStartInfo("dotnet", $"\"{typeof(WorkerHost).Assembly.Location}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["COMMERCEFLOW_DB_CONNECTION"] = connectionString;
            process = Process.Start(start)!;
            process.OutputDataReceived += (_, e) => output.Enqueue(e.Data);
            process.ErrorDataReceived += (_, e) => output.Enqueue(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
        }

        public async Task WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + Timeout;
            while (!condition())
            {
                if (process.HasExited || DateTime.UtcNow > deadline)
                    Assert.Fail("The worker did not get there. Its output:\n" + string.Join('\n', output));
                await Task.Delay(100);
            }
        }

        // A hard kill: no graceful shutdown, no cancellation token.
        public void Kill()
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }

        public void Dispose()
        {
            Kill();
            process.Dispose();
        }
    }
}
