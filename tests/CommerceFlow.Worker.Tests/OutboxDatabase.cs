using CommerceFlow.Database.Migrations;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace CommerceFlow.Worker.Tests;

// A temporary SQL Server per test class, plus the SQL the tests need. Deliberately separate from
// the code under test, so a bug there cannot hide itself.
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

    public void Clear() => Execute("TRUNCATE TABLE dbo.OutboxMessages; TRUNCATE TABLE dbo.ErpExportRequests;");

    public Guid Insert(int ageInMinutes = 0, string payload = "{}")
    {
        var id = Guid.NewGuid();
        Execute(
            """
            INSERT INTO dbo.OutboxMessages (MessageId, Type, Payload, OccurredAtUtc)
            VALUES (@Id, 'OrderCreated', @Payload, DATEADD(MINUTE, -@Age, SYSUTCDATETIME()))
            """,
            ("@Id", id), ("@Payload", payload), ("@Age", ageInMinutes));
        return id;
    }

    public (bool Processed, int FailedAttempts, string? LastError) Read(Guid id)
    {
        using var connection = new SqlConnection(ConnectionString);
        using var command = new SqlCommand(
            "SELECT ProcessedAtUtc, FailedAttempts, LastError FROM dbo.OutboxMessages WHERE MessageId = @Id", connection);
        command.Parameters.AddWithValue("@Id", id);
        connection.Open();
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return (!reader.IsDBNull(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    public int CountExportRequests(int orderId)
    {
        using var connection = new SqlConnection(ConnectionString);
        using var command = new SqlCommand("SELECT COUNT(*) FROM dbo.ErpExportRequests WHERE OrderId = @OrderId", connection);
        command.Parameters.AddWithValue("@OrderId", orderId);
        connection.Open();
        return (int)command.ExecuteScalar()!;
    }

    public void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqlConnection(ConnectionString);
        using var command = new SqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        connection.Open();
        command.ExecuteNonQuery();
    }
}
