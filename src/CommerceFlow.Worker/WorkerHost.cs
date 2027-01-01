using CommerceFlow.Modules.Ordering.Application;
using CommerceFlow.Modules.Ordering.Infrastructure;
using Hangfire;
using Hangfire.SqlServer;
using Microsoft.Data.SqlClient;
using Serilog;

namespace CommerceFlow.Worker;

// Separate from Program so tests can start the real worker against their own database.
public static class WorkerHost
{
    public static IHost Create(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);

        var connectionString = builder.Configuration["COMMERCEFLOW_DB_CONNECTION"]
            ?? throw new InvalidOperationException("COMMERCEFLOW_DB_CONNECTION must be configured.");

        builder.Services.AddSerilog(configuration => configuration
            .ReadFrom.Configuration(builder.Configuration)
            .Enrich.FromLogContext()
            .WriteTo.Console());

        builder.Services.AddSingleton<IOutboxMessageHandler>(new ErpExportRequestHandler(connectionString));
        builder.Services.AddTransient(services =>
            new OutboxDispatcher(connectionString, services.GetRequiredService<IOutboxMessageHandler>()));
        builder.Services.AddTransient<OutboxDispatchJob>();

        // Hangfire creates and owns its tables, in their own "HangFire" schema.
        builder.Services.AddHangfire(configuration => configuration
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UseSqlServerStorage(connectionString, new SqlServerStorageOptions
            {
                SqlClientFactory = SqlClientFactory.Instance,
            }));
        builder.Services.AddHangfireServer();

        var host = builder.Build();

        host.Services.GetRequiredService<IRecurringJobManager>().AddOrUpdate<OutboxDispatchJob>(
            OutboxDispatchJob.Id, job => job.RunAsync(CancellationToken.None), Cron.Minutely());

        return host;
    }
}
