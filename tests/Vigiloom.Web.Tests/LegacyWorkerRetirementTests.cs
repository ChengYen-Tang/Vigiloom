extern alias NetworkHost;

using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Hangfire.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Infrastructure.Scheduling.Jobs;
using NetworkHost::Vigiloom.Network.Application.PingHistory;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Web.Scheduling;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
[DoNotParallelize]
public sealed class LegacyWorkerRetirementTests(TestContext context)
{
    [TestMethod]
    public Task RetiresOnlySupersededTriggersWhenTheirOwnerIsReady() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            GlobalConfiguration.Configuration.UseNoOpLogProvider();
            await HangfireSchemaInstaller.InstallAsync(database.ConnectionString, token);
            IConfigurationRoot? config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Vigiloom"] = database.ConnectionString }).Build();
            ServiceCollection services = new();
            services.AddSingleton<IConfiguration>(config);
            services.AddLogging();
            services.AddHangfire((_, options) => options.UseSqlServerStorage(database.ConnectionString, SchedulingRegistration.StorageOptions(prepareSchema: false)));
            using ServiceProvider provider = services.BuildServiceProvider();
            IBackgroundJobClient jobs = provider.GetRequiredService<IBackgroundJobClient>();
            string scheduled = jobs.Create(Job.FromExpression(() => Probe(CancellationToken.None)), new ScheduledState(TimeSpan.FromHours(1)));
            string enqueued = jobs.Create(Job.FromExpression(() => Probe(CancellationToken.None)), new EnqueuedState());
            string unrelated = jobs.Create(Job.FromExpression(() => Probe(CancellationToken.None)), new EnqueuedState());
            string payload = new InvocationData("Vigiloom.Worker.Hosting.PingRetentionJob, Vigiloom.Worker", "RunAsync",
                JsonSerializer.Serialize(new[] { typeof(CancellationToken).AssemblyQualifiedName }), "[null]").SerializePayload();
            await using (SqlConnection sql = new(database.ConnectionString))
            {
                await sql.OpenAsync(token);
                await using SqlCommand command = sql.CreateCommand();
                command.CommandText = "UPDATE [hangfire].[Job] SET [InvocationData] = @payload WHERE [Id] IN (@scheduled, @enqueued)";
                command.Parameters.AddWithValue("@payload", payload);
                command.Parameters.AddWithValue("@scheduled", long.Parse(scheduled));
                command.Parameters.AddWithValue("@enqueued", long.Parse(enqueued));
                Assert.AreEqual(2, await command.ExecuteNonQueryAsync(token));
            }
            JobStorage storage = provider.GetRequiredService<JobStorage>();
            LegacyWorkerRetirement retirement = new(config, storage, jobs);
            Assert.IsFalse(await retirement.RunAsync(token));
            provider.GetRequiredService<IRecurringJobManager>().AddOrUpdate("vigiloom-ping-retention",
                Job.FromExpression<INetworkPingRetentionJob>(job => job.RunAsync(CancellationToken.None), "network"),
                Cron.Hourly(), new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
            Assert.IsFalse(await retirement.RunAsync(token));
            config["Services:Network:Url"] = "http://network";
            provider.GetRequiredService<IRecurringJobManager>().AddOrUpdate("test-legacy-worker",
                Job.FromExpression(() => Probe(CancellationToken.None)), Cron.Hourly(), new RecurringJobOptions());
            await using (SqlConnection sql = new(database.ConnectionString))
            {
                await sql.OpenAsync(token);
                await using SqlCommand command = sql.CreateCommand();
                command.CommandText = "UPDATE [hangfire].[Hash] SET [Value] = @payload WHERE [Key] = 'recurring-job:test-legacy-worker' AND [Field] = 'Job'";
                command.Parameters.AddWithValue("@payload", payload);
                Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token));
            }
            Assert.IsFalse(await retirement.RunAsync(token));
            provider.GetRequiredService<IRecurringJobManager>().RemoveIfExists("test-legacy-worker");
            Assert.IsTrue(await retirement.RunAsync(token));
            using IStorageConnection connection = storage.GetConnection();
            Assert.AreEqual("Deleted", connection.GetStateData(scheduled)?.Name);
            Assert.AreEqual("Deleted", connection.GetStateData(enqueued)?.Name);
            Assert.AreEqual("Enqueued", connection.GetStateData(unrelated)?.Name);
            Assert.AreEqual(1L, storage.GetMonitoringApi().EnqueuedCount("default"));
        }, context.CancellationToken);

    public static Task Probe(CancellationToken token) => Task.CompletedTask;

    [TestMethod]
    public Task StandaloneWebRetiresOldJobsAndSchedulesWithoutWorkerAssembly() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            GlobalConfiguration.Configuration.UseNoOpLogProvider();
            await HangfireSchemaInstaller.InstallAsync(database.ConnectionString, token);
            DbContextOptions<SchedulingDbContext> dbOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(dbOptions)) await db.Database.MigrateAsync(token);
            IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Vigiloom"] = database.ConnectionString }).Build();
            ServiceCollection services = new();
            services.AddSingleton<IConfiguration>(config);
            services.AddLogging();
            services.AddHangfire((_, options) => options.UseSqlServerStorage(database.ConnectionString, SchedulingRegistration.StorageOptions(prepareSchema: false)));
            using ServiceProvider provider = services.BuildServiceProvider();
            IBackgroundJobClient jobs = provider.GetRequiredService<IBackgroundJobClient>();
            string legacy = jobs.Create(Job.FromExpression(() => Probe(CancellationToken.None)), new ScheduledState(TimeSpan.FromHours(1)));
            string payload = new InvocationData("Vigiloom.Worker.Hosting.PingRetentionJob, Vigiloom.Worker", "RunAsync",
                JsonSerializer.Serialize(new[] { typeof(CancellationToken).AssemblyQualifiedName }), "[null]").SerializePayload();
            await using (SqlConnection sql = new(database.ConnectionString))
            {
                await sql.OpenAsync(token);
                await using SqlCommand command = sql.CreateCommand();
                command.CommandText = "UPDATE [hangfire].[Job] SET [InvocationData] = @payload WHERE [Id] = @id";
                command.Parameters.AddWithValue("@payload", payload);
                command.Parameters.AddWithValue("@id", long.Parse(legacy));
                Assert.AreEqual(1, await command.ExecuteNonQueryAsync(token));
            }
            provider.GetRequiredService<IRecurringJobManager>().AddOrUpdate("vigiloom-ping-retention",
                Job.FromExpression<INetworkPingRetentionJob>(job => job.RunAsync(CancellationToken.None), "network"),
                Cron.Minutely(), new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc });
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, "Vigiloom.slnx"))) root = root.Parent;
            Assert.IsNotNull(root);
            DirectoryInfo outputDirectory = new(AppContext.BaseDirectory);
            string buildConfiguration = outputDirectory.Parent!.Name;
            string webDirectory = Path.Combine(root.FullName, "src", "Hosts", "Vigiloom.Web", "bin", buildConfiguration, outputDirectory.Name);
            Assert.IsFalse(File.ReadAllText(Path.Combine(webDirectory, "Vigiloom.Web.deps.json")).Contains("Vigiloom.Worker/", StringComparison.Ordinal));
            Assert.IsFalse(File.Exists(Path.Combine(webDirectory, "Vigiloom.Worker.dll")));
            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            ProcessStartInfo? start = new("dotnet") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = webDirectory, RedirectStandardError = true, RedirectStandardOutput = true };
            start.ArgumentList.Add(Path.Combine(webDirectory, "Vigiloom.Web.dll"));
            start.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
            start.Environment["ConnectionStrings__Vigiloom"] = database.ConnectionString;
            start.Environment["ConnectionStrings__Scheduling"] = database.ConnectionString;
            start.Environment["Services__Web__Url"] = $"http://127.0.0.1:{port}";
            start.Environment["Services__Operations__Url"] = "http://127.0.0.1:1";
            start.Environment["Services__Network__Url"] = "http://127.0.0.1:1";
            start.Environment["Services__Resources__Url"] = "http://127.0.0.1:1";
            start.Environment["Services__Observability__Url"] = "http://127.0.0.1:1";
            start.Environment["Vigiloom__SelfTelemetry__Enabled"] = "false";
            start.Environment["Logging__LogLevel__Default"] = "Warning";
            using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Web.");
            Task<string> errors = process.StandardError.ReadToEndAsync(token);
            Task<string> output = process.StandardOutput.ReadToEndAsync(token);
            try
            {
                using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(75));
                using IStorageConnection storage = provider.GetRequiredService<JobStorage>().GetConnection();
                while (storage.GetStateData(legacy)?.Name != "Deleted")
                {
                    if (process.HasExited) Assert.Fail($"Standalone Web exited with code {process.ExitCode}: {await errors} {await output}");
                    await Task.Delay(250, deadline.Token);
                }
                await using (SqlConnection sql = new(database.ConnectionString))
                {
                    await sql.OpenAsync(deadline.Token);
                    await using SqlCommand command = sql.CreateCommand();
                    command.CommandText = """
                        UPDATE [hangfire].[Hash] SET [Value] = @past WHERE [Key] = 'recurring-job:vigiloom-ping-retention' AND [Field] = 'LastExecution';
                        IF @@ROWCOUNT = 0 INSERT INTO [hangfire].[Hash] ([Key], [Field], [Value]) VALUES ('recurring-job:vigiloom-ping-retention', 'LastExecution', @past);
                        UPDATE [hangfire].[Set] SET [Score] = 0 WHERE [Key] = 'recurring-jobs' AND [Value] = 'vigiloom-ping-retention';
                        """;
                    command.Parameters.AddWithValue("@past", DateTime.UtcNow.AddMinutes(-2).ToString("O"));
                    await command.ExecuteNonQueryAsync(deadline.Token);
                }
                IMonitoringApi monitor = provider.GetRequiredService<JobStorage>().GetMonitoringApi();
                while (monitor.EnqueuedCount("network") == 0)
                {
                    if (process.HasExited) Assert.Fail($"Standalone Web exited with code {process.ExitCode}: {await errors} {await output}");
                    await Task.Delay(250, deadline.Token);
                }
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                using CancellationTokenSource cleanupTimeout = new(TimeSpan.FromSeconds(10));
                await process.WaitForExitAsync(cleanupTimeout.Token);
            }
        }, context.CancellationToken);
}
