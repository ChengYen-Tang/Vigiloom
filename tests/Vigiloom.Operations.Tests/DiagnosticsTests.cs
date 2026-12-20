using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Microsoft.Data.SqlClient;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class DiagnosticsTests(TestContext context)
{
    [TestMethod]
    public Task SharedHangfireAndLocalOutboxUseTheirOwnDatabases() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operations, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (scheduling, token) =>
        {
            ServiceCollection services = new();
            services.AddModuleSqlServer<SchedulingDbContext>(operations.ConnectionString, "scheduling");
            services.AddModuleSqlServer<OperationsDbContext>(operations.ConnectionString, "operations");
            using ServiceProvider provider = services.BuildServiceProvider();
            await using (SchedulingDbContext db = await provider.GetRequiredService<IDbContextFactory<SchedulingDbContext>>().CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                Guid id = Guid.CreateVersion7();
                string payload = "{}";
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO scheduling.Outbox (MessageId, MessageType, Payload, CreatedAt, AvailableAt, State, Attempts)
                    VALUES ({id}, 'test', {payload}, SYSDATETIMEOFFSET(), SYSDATETIMEOFFSET(), 0, 0)
                    """, token);
            }
            IDbContextFactory<OperationsDbContext> operationsFactory = provider.GetRequiredService<IDbContextFactory<OperationsDbContext>>();
            await using (OperationsDbContext db = await operationsFactory.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            Guid bootId = Guid.CreateVersion7();
            await HangfireSchemaInstaller.InstallAsync(scheduling.ConnectionString, token);
            await using (SqlConnection connection = new(scheduling.ConnectionString))
            {
                await connection.OpenAsync(token);
                await using SqlCommand command = new("INSERT INTO hangfire.Server (Id, Data, LastHeartbeat) VALUES ('test-worker', '{}', SYSUTCDATETIME())", connection);
                await command.ExecuteNonQueryAsync(token);
            }
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Operations"] = operations.ConnectionString,
                    ["ConnectionStrings:Scheduling"] = scheduling.ConnectionString
                }));
                web.ConfigureTestServices(HostWorkers.RemoveBackgroundWork);
            });
            using HttpClient client = host.CreateClient();
            NetworkDiagnosticsStore store = new(operationsFactory);
            NetworkDiagnosticUpdate first = new(bootId, new(null, null, 0, ScannerDiagnosticFailure.None),
                new(DateTimeOffset.UtcNow, null, 0, ScannerDiagnosticFailure.None));
            await Task.WhenAll(store.SaveAsync(first, token), store.SaveAsync(first, token));
            Assert.AreEqual(bootId, Assert.ContainsSingle((await store.ReadAsync(token)).Workers).BootId);
            Guid secondBoot = Guid.CreateVersion7();
            using HttpResponseMessage second = await client.PostAsJsonAsync("/internal/v1/diagnostics/workers", new NetworkDiagnosticUpdate(secondBoot,
                new(DateTimeOffset.UtcNow, null, 0, ScannerDiagnosticFailure.None), new(null, null, 0, ScannerDiagnosticFailure.None)), token);
            second.EnsureSuccessStatusCode();
            using HttpResponseMessage updated = await client.PostAsJsonAsync("/internal/v1/diagnostics/workers", new NetworkDiagnosticUpdate(bootId,
                new(DateTimeOffset.UtcNow, null, 0, ScannerDiagnosticFailure.None), new(null, DateTimeOffset.UtcNow, 2, ScannerDiagnosticFailure.Timeout)), token);
            updated.EnsureSuccessStatusCode();
            WorkOverview? overview = await client.GetFromJsonAsync<WorkOverview>("/internal/v1/diagnostics/jobs", token);
            Assert.IsNotNull(overview);
            Assert.AreEqual(1, overview.PendingMessages);
            Assert.AreEqual(0, overview.FailedMessages);
            SchedulerHeartbeatsInfo? heartbeat = await client.GetFromJsonAsync<SchedulerHeartbeatsInfo>("/internal/v1/diagnostics/scheduler", token);
            Assert.HasCount(1, heartbeat!.Values);
            Assert.IsNotNull(heartbeat.Values[0]);
            WorkerDiagnosticsInfo? workers = await client.GetFromJsonAsync<WorkerDiagnosticsInfo>("/internal/v1/diagnostics/workers", token);
            Assert.HasCount(2, workers!.Workers);
            WorkerDiagnosticInfo actual = workers.Workers.Single(item => item.BootId == bootId);
            Assert.AreEqual(TimeSpan.FromSeconds(120), actual.LeaseUntil - actual.ObservedAt);
            Assert.IsNull(actual.Speed.LastSuccess);
            Assert.IsNotNull(actual.Speed.LastFailure);
            Assert.AreEqual(2, actual.Speed.ConsecutiveFailures);
            Assert.AreEqual(ScannerDiagnosticFailure.Timeout, actual.Speed.FailureKind);
            await using (OperationsDbContext db = await operationsFactory.CreateDbContextAsync(token))
                await db.Database.ExecuteSqlAsync($"UPDATE [operations].[NetworkDiagnostics] SET [LeaseUntil] = DATEADD(second, -1, SYSDATETIMEOFFSET()) WHERE [Id] = {secondBoot}", token);
            await store.SaveAsync(first, token);
            Assert.AreEqual(bootId, Assert.ContainsSingle((await store.ReadAsync(token)).Workers).BootId);
            Assert.AreEqual(1, await store.CleanupExpiredAsync(token));
            workers = await client.GetFromJsonAsync<WorkerDiagnosticsInfo>("/internal/v1/diagnostics/workers", token);
            Assert.AreEqual(bootId, Assert.ContainsSingle(workers!.Workers).BootId);
        }, outerToken), context.CancellationToken);
}
