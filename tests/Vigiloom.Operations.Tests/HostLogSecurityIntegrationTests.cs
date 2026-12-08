extern alias SecurityHost;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Operations.Tests.Fixtures;
using Vigiloom.Operations.Persistence;
using SecurityHost::Vigiloom.Security.Application.Detection;
using SecurityHost::Vigiloom.Security.Application.Contracts;
using SecurityHost::Vigiloom.Security.Domain.Intelligence;
using SecurityHost::Vigiloom.Security.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostLogSecurityIntegrationTests(TestContext context)
{
    [TestMethod]
    public Task OfflineSecurityReceivesHostLogAndDeduplicatesRedelivery()
    {
        string? port = Environment.GetEnvironmentVariable("VIGILOOM_TEST_RABBITMQ_PORT");
        if (string.IsNullOrWhiteSpace(port)) Assert.Inconclusive("Set VIGILOOM_TEST_RABBITMQ_PORT to an isolated test broker.");
        return SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (operationsDb, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (securityDb, token) =>
        {
            DbContextOptions<OperationsDbContext> operations = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            DbContextOptions<CentralLogsDbContext> logs = new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;
            DbContextOptions<LogAdmissionDbContext> quota = new DbContextOptionsBuilder<LogAdmissionDbContext>().UseSqlServer(operationsDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "logquota")).Options;
            DbContextOptions<SecurityAnalysisDbContext> securityOptions = new DbContextOptionsBuilder<SecurityAnalysisDbContext>().UseSqlServer(securityDb.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
            await using (OperationsDbContext db = new(operations)) await db.Database.MigrateAsync(token);
            await using (CentralLogsDbContext db = new(logs)) await db.Database.MigrateAsync(token);
            await using (LogAdmissionDbContext db = new(quota)) await db.Database.MigrateAsync(token);
            foreach (string? connection in new[] { operationsDb.ConnectionString, securityDb.ConnectionString })
            {
                DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(connection,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
                await using SchedulingDbContext db = new(options);
                await db.Database.MigrateAsync(token);
            }
            DateTimeOffset now = DateTimeOffset.UtcNow;
            IntelligenceSource source = new() { Key = "signature-base", Enabled = true, IocDetectionEnabled = true, LastSuccessfulCheckAt = now };
            IntelligenceRevision revision = new()
            { SourceId = source.Id, UpstreamVersion = new string('a', 40), RetrievedAt = now,
                Digest = new byte[32], Artifact = [1], SchemaVersion = "1", MappingVersion = "1", LicenseEvidence = "test", Normalized = true };
            IntelligenceActivation activation = new() { SourceId = source.Id, RevisionId = revision.Id, ActivatedAt = now };
            await using (SecurityAnalysisDbContext db = new(securityOptions))
            {
                await db.Database.MigrateAsync(token);
                db.IntelligenceSources.Add(source); db.IntelligenceRevisions.Add(revision); db.IntelligenceActivations.Add(activation);
                await db.SaveChangesAsync(token);
            }
            IocSourceSnapshot selection = new(IocSourceAvailability.Ready, source.Id, revision.Id, Convert.ToBase64String(activation.Version), revision.UpstreamVersion, "test", 1, 0);
            string queue = "vigiloom-hostlogs-test-" + Guid.CreateVersion7().ToString("N");
            await using TestBroker broker = new(port, queue);
            using WebApplicationFactory<Program> operationsHost = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("Temporal:EnableOperationsWorker", "false");
                foreach ((string key, string? value) in broker.Settings) web.UseSetting(key, value);
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = operationsDb.ConnectionString }));
            });
            using HttpClient operationsClient = operationsHost.CreateClient();
            const string xml = """
                <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event"><System><EventID>3</EventID><Channel>Microsoft-Windows-Sysmon/Operational</Channel></System><EventData><Data Name="DestinationIp">192.0.2.1</Data></EventData></Event>
                """;
            AgentLogRecord item = new(Guid.CreateVersion7(), now, xml, null, 3, null, null, null);
            AgentLogBatch batch = new(AgentLogBatchCodec.SchemaVersion, Guid.CreateVersion7(), now,
                Guid.CreateVersion7(), AgentLogSourceKind.WindowsEvent, "Sysmon", 1, [item]);
            HostLogSubmission submission = new(Guid.CreateVersion7(), Guid.CreateVersion7(), 0, batch);
            using (HttpResponseMessage response = await operationsClient.PostAsJsonAsync("/internal/v1/host-logs", submission, token))
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Guid deliveryId;
            DbContextOptions<SchedulingDbContext> opsScheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(operationsDb.ConnectionString).Options;
            await using (SchedulingDbContext db = new(opsScheduling))
            {
                deliveryId = await db.Database.SqlQuery<Guid>($"SELECT MessageId AS [Value] FROM scheduling.Outbox WHERE MessageType = {EventOutboxHandler.Type}").SingleAsync(token);
                DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(45);
                while (await db.Database.SqlQuery<int>($"SELECT State AS [Value] FROM scheduling.Outbox WHERE MessageId = {deliveryId}").SingleAsync(token) != 2)
                {
                    if (DateTimeOffset.UtcNow >= deadline) Assert.Fail("Host log was not delivered to RabbitMQ.");
                    await Task.Delay(250, token);
                }
            }
            await using (CentralLogsDbContext waiting = new(logs))
                Assert.IsTrue(await waiting.HostLogSecurityReferences.AnyAsync(reference => reference.DeliveryId == deliveryId, token));
            TaskCompletionSource twiceCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int completions = 0;
            using WebApplicationFactory<SecurityHost::Program> securityHost = new WebApplicationFactory<SecurityHost::Program>().WithWebHostBuilder(web =>
            {
                web.UseSetting("Hangfire:Enabled", "false");
                web.UseSetting("Temporal:Enabled", "false");
                web.UseSetting("RabbitMQ:Enabled", "true");
                foreach ((string key, string? value) in broker.Settings) web.UseSetting(key, value);
                web.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Security"] = securityDb.ConnectionString }));
                web.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IIocSource>();
                    services.AddSingleton<IIocSource>(new Source(selection));
                    services.AddHttpClient(nameof(IHostLogReader)).ConfigurePrimaryHttpMessageHandler(() => operationsHost.Server.CreateHandler());
                    services.AddHttpClient("operations").ConfigurePrimaryHttpMessageHandler(() => new CountCompletions(
                        operationsHost.Server.CreateHandler(), () =>
                        {
                            if (Interlocked.Increment(ref completions) == 2) twiceCompleted.TrySetResult();
                        }));
                });
            });
            using HttpClient securityClient = securityHost.CreateClient();
            RabbitEventPublisher publisher = operationsHost.Services.GetRequiredService<RabbitEventPublisher>();
            HostLogDispatch dispatch = new(submission.AgentId, submission.DeviceId, submission.DeviceGeneration, [item.MessageId]);
            await publisher.PublishAsync(new ServiceEvent(deliveryId, HostLogDispatch.CombinedMessageType,
                JsonSerializer.Serialize(dispatch)), token);
            await twiceCompleted.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            await using (CentralLogsDbContext current = new(logs))
                Assert.IsFalse(await current.HostLogSecurityReferences.AnyAsync(token));
            await using SecurityAnalysisDbContext check = new(securityOptions);
            SecurityHost::Vigiloom.Security.Domain.Detection.IocDetection detection = await check.IocDetections.SingleAsync(token);
            Assert.AreEqual(item.MessageId, detection.MessageId);
            Assert.AreEqual("192.0.2.1", detection.Value);
            Assert.AreEqual(1L, await check.Database.SqlQueryRaw<long>("SELECT COUNT_BIG(*) AS [Value] FROM scheduling.WorkReceipts").SingleAsync(token));
        }, outerToken), context.CancellationToken);
    }

    private sealed class Source(IocSourceSnapshot selection) : IIocSource
    {
        public Task<IocSourceSnapshot> GetActiveAsync(CancellationToken token) => Task.FromResult(selection);
        public Task<IocSourceFile> ReadFileAsync(IocSourceSnapshot snapshot, string path, CancellationToken token) =>
            Task.FromResult(new IocSourceFile(IocSourceAvailability.Ready, path, null, null, null, null, null,
                path.Contains("c2", StringComparison.Ordinal) ? "192.0.2.1"u8.ToArray() : []));
    }

    private sealed class CountCompletions(HttpMessageHandler inner, Action completed) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode && request.RequestUri!.AbsolutePath.EndsWith("/complete", StringComparison.Ordinal))
                completed();
            return response;
        }
    }
}
