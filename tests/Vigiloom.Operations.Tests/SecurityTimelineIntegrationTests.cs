extern alias SecurityHost;

using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Tests.Fixtures;
using SecurityHost::Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SecurityTimelineIntegrationTests(TestContext context)
{
    [TestMethod]
    public Task CancelledYaraAppearsInOperationsTimelineThroughRabbitMq()
    {
        string? address = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL_ISOLATED");
        if (string.IsNullOrWhiteSpace(address)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL_ISOLATED to a disposable Temporal instance.");
        string? rabbitPort = Environment.GetEnvironmentVariable("VIGILOOM_TEST_RABBITMQ_PORT");
        if (string.IsNullOrWhiteSpace(rabbitPort)) Assert.Inconclusive("Set VIGILOOM_TEST_RABBITMQ_PORT to an isolated test broker.");
        return SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDb, outerToken) =>
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (securityDb, token) =>
            {
                DbContextOptions<OperationsDbContext> operationsOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(operationsDb.ConnectionString,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
                await using (OperationsDbContext db = new(operationsOptions)) await db.Database.MigrateAsync(token);
                DbContextOptions<SecurityAnalysisDbContext> securityOptions = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(securityDb.ConnectionString,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
                await using (SecurityAnalysisDbContext db = new(securityOptions)) await db.Database.MigrateAsync(token);
                foreach (string? connection in new[] { operationsDb.ConnectionString, securityDb.ConnectionString })
                {
                    DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(connection,
                        sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
                    await using SchedulingDbContext db = new(options);
                    await db.Database.MigrateAsync(token);
                }
                string queue = "vigiloom-timeline-test-" + Guid.CreateVersion7().ToString("N");
                await using TestBroker rabbit = new(rabbitPort, queue);
                using WebApplicationFactory<Program> operations = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
                {
                    web.UseSetting("Hangfire:Enabled", "false");
                    web.UseSetting("Work:OperationsQueue", queue);
                    web.UseSetting("Work:AuditQueue", queue + "-audit");
                    web.UseSetting("Temporal:Address", address);
                    foreach ((string key, string? value) in rabbit.Settings) web.UseSetting(key, value);
                    web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                    { ["ConnectionStrings:Operations"] = operationsDb.ConnectionString }));
                });
                using HttpClient operationsClient = operations.CreateClient();
                using WebApplicationFactory<SecurityHost::Program> security = new WebApplicationFactory<SecurityHost::Program>().WithWebHostBuilder(web =>
                {
                    web.UseSetting("Work:SecurityQueue", queue + "-security");
                    web.UseSetting("Work:SecurityLogQueue", queue + "-logs");
                    web.UseSetting("Temporal:Address", address);
                    foreach ((string key, string? value) in rabbit.Settings) web.UseSetting(key, value);
                    web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                    { ["ConnectionStrings:Security"] = securityDb.ConnectionString,
                        ["Work:OperationsQueue"] = queue, ["Work:AgentQueue"] = queue + "-agent" }));
                });
                using HttpClient securityClient = security.CreateClient();
                await using (SqlConnection connection = new(securityDb.ConnectionString))
                {
                    await connection.OpenAsync(token);
                    await using SqlTransaction transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
                    await using AsyncServiceScope scope = security.Services.CreateAsyncScope();
                    INotificationWriter writer = scope.ServiceProvider.GetRequiredService<INotificationWriter>();
                    await writer.WriteAsync(new NotificationRequest(Guid.CreateVersion7(), "sigma", DateTimeOffset.UtcNow,
                        "Security alert", new string('測', 25000)), connection, transaction, token);
                    await transaction.RollbackAsync(token);
                }
                RegisteredAgentIdentity identity = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 1);
                using HttpResponseMessage created = await securityClient.PostAsJsonAsync("/internal/v1/yara-scans/create", new
                {
                    Identity = identity, Request = new YaraScanRequest("/tmp/test", "rule test { condition: true }", 1024, 30), ActorId = Guid.CreateVersion7()
                }, token);
                created.EnsureSuccessStatusCode();
                YaraScanJob? job = await created.Content.ReadFromJsonAsync<YaraScanJob>(cancellationToken: token);
                using HttpResponseMessage cancelled = await securityClient.PostAsync($"/internal/v1/yara-scans/devices/{identity.DeviceId:D}/{job!.Id:D}/cancel", null, token);
                Assert.AreEqual(HttpStatusCode.NoContent, cancelled.StatusCode);
                string from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"));
                string until = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(5).ToString("O"));
                DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(45);
                EventTimelinePage? page;
                do
                {
                    page = await operationsClient.GetFromJsonAsync<EventTimelinePage>($"/internal/v1/events?source=yara&from={from}&until={until}", token);
                    if (page!.Items.Count != 0) break;
                    await Task.Delay(250, token);
                } while (DateTimeOffset.UtcNow < deadline);
                EventTimelineEntry entry = Assert.ContainsSingle(page!.Items);
                Assert.AreEqual(identity.DeviceId, entry.ResourceId);
                Assert.Contains(job.Id.ToString("D"), entry.Evidence);
                Assert.Contains("/tmp/test", entry.Summary);
            }, outerToken), context.CancellationToken);
    }
}
