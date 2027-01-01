using System.Text.Json;
using CommerceFlow.Database.Migrations;
using CommerceFlow.Modules.Ordering.Application;
using CommerceFlow.Modules.Ordering.Infrastructure;

namespace CommerceFlow.Worker.Tests;

public class ErpExportRequestHandlerTests : IClassFixture<OutboxDatabase>
{
    private readonly OutboxDatabase database;
    private readonly ErpExportRequestHandler handler;

    public ErpExportRequestHandlerTests(OutboxDatabase database)
    {
        this.database = database;
        database.Clear();
        handler = new ErpExportRequestHandler(database.ConnectionString);
    }

    [Fact]
    public async Task SameMessageTwice_AddsTheOrderOnce()
    {
        var message = OrderCreated("""{"OrderId":42,"CustomerId":1,"Items":[]}""");

        await handler.HandleAsync(message, default);
        await handler.HandleAsync(message, default);

        Assert.Equal(1, database.CountExportRequests(42));
    }

    [Fact]
    public async Task SameMessageManyTimesAtOnce_AddsTheOrderOnce()
    {
        var message = OrderCreated("""{"OrderId":42}""");

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => handler.HandleAsync(message, default))));

        Assert.Equal(1, database.CountExportRequests(42));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("""{"CustomerId":1}""")]
    public async Task BrokenPayload_IsRejected(string payload)
    {
        await Assert.ThrowsAsync<JsonException>(() => handler.HandleAsync(OrderCreated(payload), default));

        Assert.Equal(0, database.CountExportRequests(0));
    }

    [Fact]
    public async Task UnknownMessageType_IsRejected()
    {
        var message = OrderCreated("""{"OrderId":42}""") with { Type = "SomethingElse" };

        await Assert.ThrowsAsync<NotSupportedException>(() => handler.HandleAsync(message, default));

        Assert.Equal(0, database.CountExportRequests(42));
    }

    // reset-data restarts order ids at 1. A leftover row would make a new order look already listed.
    [Fact]
    public async Task ResetData_ClearsTheList()
    {
        await handler.HandleAsync(OrderCreated("""{"OrderId":1}"""), default);

        Environment.SetEnvironmentVariable("CommerceFlowEnvironment", "Test");
        Assert.True(MigrationRunner.ResetData(database.ConnectionString));

        Assert.Equal(0, database.CountExportRequests(1));
    }

    private static OutboxMessage OrderCreated(string payload) =>
        new(Guid.NewGuid(), "OrderCreated", payload, DateTime.UtcNow);
}
