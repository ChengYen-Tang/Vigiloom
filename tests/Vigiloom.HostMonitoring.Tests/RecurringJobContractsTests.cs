using Hangfire;
using Hangfire.Common;
using Hangfire.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Infrastructure.Scheduling.Jobs;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class RecurringJobContractsTests(TestContext context)
{
    [TestMethod]
    public void HangfireReadsFiltersFromSharedContracts()
    {
        Job speed = Job.FromExpression<INetworkAutomaticSpeedJob>(work => work.RunAsync(CancellationToken.None), "network");
        Job retention = Job.FromExpression<INetworkPingRetentionJob>(work => work.RunAsync(CancellationToken.None), "network");
        object[] speedFilters = JobFilterProviders.Providers.GetFilters(speed).Select(filter => filter.Instance).ToArray();
        object[] retentionFilters = JobFilterProviders.Providers.GetFilters(retention).Select(filter => filter.Instance).ToArray();
        Assert.Contains(filter => filter.Attempts == 0, speedFilters.OfType<AutomaticRetryAttribute>());
        Assert.Contains(filter => filter.Attempts == 3, retentionFilters.OfType<AutomaticRetryAttribute>());
        Assert.IsNotEmpty(retentionFilters.OfType<DisableConcurrentExecutionAttribute>());
    }

    [TestMethod]
    public Task SharedScheduleRunsWithoutNetworkHostAssembly() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            Assert.DoesNotContain(assembly => assembly.GetName().Name == "Vigiloom.Network", AppDomain.CurrentDomain.GetAssemblies());
            ServiceCollection services = new();
            services.AddLogging();
            TestPingJob job = new();
            services.AddSingleton<INetworkPingRollupJob>(job);
            services.AddHangfire((_, settings) => settings.SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                .UseSimpleAssemblyNameTypeSerializer().UseRecommendedSerializerSettings()
                .UseSqlServerStorage(database.ConnectionString, new SqlServerStorageOptions
                { PrepareSchemaIfNecessary = true, QueuePollInterval = TimeSpan.FromSeconds(1) }));
            using ServiceProvider provider = services.BuildServiceProvider();
            JobStorage storage = provider.GetRequiredService<JobStorage>();
            IRecurringJobManager manager = provider.GetRequiredService<IRecurringJobManager>();
            Job invocation = Job.FromExpression<INetworkPingRollupJob>(work => work.RunAsync(CancellationToken.None), "network");
            manager.AddOrUpdate("test-network-ping", invocation, Cron.Minutely(), new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
            await using (SqlConnection sql = new(database.ConnectionString))
            {
                await sql.OpenAsync(token);
                await using SqlCommand command = sql.CreateCommand();
                command.CommandText = "UPDATE [hangfire].[Set] SET [Score] = 0 WHERE [Key] = 'recurring-jobs' AND [Value] = 'test-network-ping'; UPDATE [hangfire].[Hash] SET [Value] = @past WHERE [Key] = 'recurring-job:test-network-ping' AND [Field] = 'NextExecution'; UPDATE [hangfire].[Hash] SET [Value] = @past WHERE [Key] = 'recurring-job:test-network-ping' AND [Field] = 'LastExecution'; IF @@ROWCOUNT = 0 INSERT INTO [hangfire].[Hash] ([Key], [Field], [Value]) VALUES ('recurring-job:test-network-ping', 'LastExecution', @past)";
                command.Parameters.AddWithValue("@past", DateTime.UtcNow.AddMinutes(-2).ToString("O"));
                await command.ExecuteNonQueryAsync(token);
            }
            using BackgroundJobServer scheduler = new(new BackgroundJobServerOptions
            {
                Queues = ["scheduler"], WorkerCount = 1, Activator = provider.GetRequiredService<JobActivator>()
            }, storage);
            using BackgroundJobServer worker = new(new BackgroundJobServerOptions
            {
                Queues = ["network"], WorkerCount = 1, IsLightweightServer = true,
                Activator = provider.GetRequiredService<JobActivator>()
            }, storage);
            await job.Executed.Task.WaitAsync(TimeSpan.FromSeconds(20), token);
            Assert.DoesNotContain(assembly => assembly.GetName().Name == "Vigiloom.Network", AppDomain.CurrentDomain.GetAssemblies());
        }, context.CancellationToken);

    private sealed class TestPingJob : INetworkPingRollupJob
    {
        internal TaskCompletionSource Executed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task RunAsync(CancellationToken token) { Executed.TrySetResult(); return Task.CompletedTask; }
    }
}
