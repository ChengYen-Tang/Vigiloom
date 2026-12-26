using System.Text.Json;
using Hangfire;
using Hangfire.Common;
using Hangfire.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Vigiloom.HostMonitoring.Application.HostMetrics;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Infrastructure.Scheduling.Jobs;

namespace Vigiloom.Capacity;

internal static class ScheduleCostProbe
{
    // Run real empty retention jobs in a fixture. Only manual triggers can enqueue, so wall time cannot add jobs.
    public static async Task RunAsync(string database, CancellationToken token)
    {
        using WorkloadPool pool = new(database, "retention");
        Hosts hosts = new(pool.ConnectionString, 1, null, 1);
        await hosts.InitializeAsync(token);
        ServiceCollection services = new();
        services.AddLogging();
        services.AddSingleton<IHostMetricMaintenance>(new HostMetricMaintenance(hosts.Contexts, NullLogger<HostMetricMaintenance>.Instance));
        SqlServerStorageOptions options = SchedulingRegistration.StorageOptions(prepareSchema: true);
        options.QueuePollInterval = TimeSpan.FromSeconds(1);
        services.AddHangfire((_, settings) => settings.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer().UseRecommendedSerializerSettings().UseSqlServerStorage(database, options));
        await using ServiceProvider provider = services.BuildServiceProvider();
        JobStorage storage = provider.GetRequiredService<JobStorage>();
        IRecurringJobManager manager = provider.GetRequiredService<IRecurringJobManager>();
        const string id = "vigiloom-host-service-metric-retention";
        manager.AddOrUpdate(id, Job.FromExpression<IHostMetricMaintenance>(job => job.RetainAsync(CancellationToken.None), "host"),
            Cron.Minutely(), new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
        using BackgroundJobServer worker = new(new BackgroundJobServerOptions
        {
            Queues = ["host"], WorkerCount = 1, IsLightweightServer = true, Activator = provider.GetRequiredService<JobActivator>()
        }, storage);
        await using SqlConnection connection = new(database);
        await connection.OpenAsync(token);
        await using SqlCommand completed = connection.CreateCommand();
        completed.CommandText = "SELECT COUNT(*) FROM hangfire.Job WHERE StateName = 'Succeeded' AND ExpireAt IS NOT NULL";
        await using SqlCommand space = connection.CreateCommand();
        space.CommandText = """
            SELECT SUM(used_page_count) * 8, SUM(reserved_page_count) * 8
            FROM sys.dm_db_partition_stats WHERE OBJECT_SCHEMA_NAME(object_id) = 'hangfire'
            """;
        int triggered = 0;
        Storage baseline = await Storage.ReadAsync(database, token);
        foreach (int count in new[] { 0, 288, 1440 })
        {
            for (; triggered < count; triggered++)
            {
                token.ThrowIfCancellationRequested();
                ArgumentException.ThrowIfNullOrEmpty(((IRecurringJobManagerV2)manager).TriggerJob(id));
            }
            while (Convert.ToInt32(await completed.ExecuteScalarAsync(token)) != count)
                await Task.Delay(200, token);
            Storage delta = (await Storage.ReadAsync(database, token)).Since(baseline);
            await using SqlDataReader reader = await space.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            Console.WriteLine(JsonSerializer.Serialize(new { count, usedKiB = reader.GetInt64(0),
                reservedKiB = reader.GetInt64(1), delta.LogWrittenBytes }));
        }
    }
}
