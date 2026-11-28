using Hangfire.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace Vigiloom.Infrastructure.Scheduling;

public static class SchedulingRegistration
{
    public const string HangfireSchema = "hangfire";

    public static string Connection(IConfiguration configuration) => configuration.GetConnectionString("Vigiloom")
        ?? throw new InvalidOperationException("ConnectionStrings:Vigiloom is required.");

    public static string HangfireConnection(IConfiguration configuration) => configuration.GetConnectionString("Scheduling") ?? Connection(configuration);

    public static SqlServerStorageOptions StorageOptions(bool prepareSchema) => new()
    {
        SchemaName = HangfireSchema,
        PrepareSchemaIfNecessary = prepareSchema,
        SqlClientFactory = SqlClientFactory.Instance,
        UseRecommendedIsolationLevel = true,
        DisableGlobalLocks = true,
        QueuePollInterval = TimeSpan.FromSeconds(15)
    };
}
