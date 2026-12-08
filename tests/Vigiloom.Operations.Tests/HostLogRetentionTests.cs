using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;
using Vigiloom.Contracts.Agent;
using Vigiloom.Infrastructure.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Operations.Domain.Logs;
using Vigiloom.Operations.HostLogs;
using Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Operations.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HostLogRetentionTests(TestContext context)
{
    [TestMethod]
    public Task PendingDeliveriesProtectLogsUntilEachOneFinishes() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<CentralLogsDbContext> options = new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;
            PooledDbContextFactory<CentralLogsDbContext> factory = new(options);
            Guid agent = Guid.CreateVersion7(); Guid protectedId = Guid.CreateVersion7(); Guid freeId = Guid.CreateVersion7();
            Guid first = Guid.CreateVersion7(); Guid second = Guid.CreateVersion7();
            DateTimeOffset received = DateTimeOffset.UtcNow.AddDays(-30); DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-10);
            await using (CentralLogsDbContext db = await factory.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                foreach (Guid message in new[] { protectedId, freeId })
                {
                    Guid batch = Guid.CreateVersion7(); Guid source = Guid.CreateVersion7();
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO logs.HostLogs (AgentId, BatchId, Ordinal, MessageId, SourceId, SourceKind, SourceName, ParserVersion, ReceivedAt, Content)
                        VALUES ({agent}, {batch}, 0, {message}, {source}, 0, N'system', 1, {received}, N'event')
                        """, token);
                }
                db.HostLogSecurityReferences.AddRange(new HostLogSecurityReference { DeliveryId = first, AgentId = agent, MessageId = protectedId },
                    new HostLogSecurityReference { DeliveryId = second, AgentId = agent, MessageId = protectedId });
                await db.SaveChangesAsync(token);
            }
            HostLogRetention retention = new(factory, new ReceiptClientFactory());
            Assert.AreEqual(1L, await retention.CountAsync(cutoff, token));
            Assert.AreEqual(1, await retention.DeleteAsync(cutoff, 500, token));
            await using (CentralLogsDbContext db = await factory.CreateDbContextAsync(token))
                await db.HostLogSecurityReferences.Where(x => x.DeliveryId == first).ExecuteDeleteAsync(token);
            Assert.AreEqual(0L, await retention.CountAsync(cutoff, token));
            await using (CentralLogsDbContext db = await factory.CreateDbContextAsync(token))
                await db.HostLogSecurityReferences.Where(x => x.DeliveryId == second).ExecuteDeleteAsync(token);
            Assert.AreEqual(1L, await retention.CountAsync(cutoff, token));
            Assert.AreEqual(1, await retention.DeleteAsync(cutoff, 500, token));
        }, context.CancellationToken);
    [TestMethod]
    public Task MigrationProtectsPreviouslyDispatchedTemporalWork() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<CentralLogsDbContext> options = new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;
            await using CentralLogsDbContext db = new(options);
            await db.GetService<IMigrator>().MigrateAsync("20261125203859_CentralLogs", token);
            await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA scheduling", token);
            await db.Database.ExecuteSqlRawAsync("CREATE TABLE scheduling.Outbox (MessageId uniqueidentifier NOT NULL, MessageType nvarchar(128) NOT NULL, Payload nvarchar(max) NOT NULL)", token);
            Guid delivery = Guid.CreateVersion7(); Guid agent = Guid.CreateVersion7(); Guid message = Guid.CreateVersion7();
            Guid batch = Guid.CreateVersion7(); Guid source = Guid.CreateVersion7(); DateTimeOffset received = DateTimeOffset.UtcNow.AddDays(-30);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO logs.HostLogs (AgentId, BatchId, Ordinal, MessageId, SourceId, SourceKind, SourceName, ParserVersion, ReceivedAt, Content)
                VALUES ({agent}, {batch}, 0, {message}, {source}, 0, N'system', 1, {received}, N'event')
                """, token);
            HostLogDispatch dispatch = new(agent, Guid.CreateVersion7(), 1, [message]);
            TemporalWorkRequest work = new("security", new ServiceWork(HostLogDispatch.CombinedMessageType, JsonSerializer.Serialize(dispatch)));
            string payload = JsonSerializer.Serialize(work);
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO scheduling.Outbox VALUES ({delivery}, N'temporal.service-work', {payload})", token);
            await db.Database.MigrateAsync(token);
            HostLogSecurityReference reference = await db.HostLogSecurityReferences.SingleAsync(token);
            Assert.AreEqual(delivery, reference.DeliveryId);
            Assert.AreEqual(agent, reference.AgentId);
            Assert.AreEqual(message, reference.MessageId);
        }, context.CancellationToken);

    [TestMethod]
    public Task ReconciliationReachesCompletedWorkPastTheFirstPage() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<CentralLogsDbContext> options = new DbContextOptionsBuilder<CentralLogsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options;
            PooledDbContextFactory<CentralLogsDbContext> factory = new(options);
            Guid agent = Guid.CreateVersion7(); Guid source = Guid.CreateVersion7(); Guid batch = Guid.CreateVersion7();
            DateTimeOffset received = DateTimeOffset.UtcNow.AddDays(-30); DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddDays(-10);
            var ids = Enumerable.Range(0, 501).Select(_ => new { DeliveryId = Guid.CreateVersion7(), MessageId = Guid.CreateVersion7() }).ToArray();
            await using CentralLogsDbContext db = await factory.CreateDbContextAsync(token);
            await db.Database.MigrateAsync(token);
            string json = JsonSerializer.Serialize(ids);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO logs.HostLogs (AgentId, BatchId, Ordinal, MessageId, SourceId, SourceKind, SourceName, ParserVersion, ReceivedAt, Content)
                SELECT {agent}, {batch}, 0, item.MessageId, {source}, 0, N'system', 1, {received}, N'event'
                FROM OPENJSON({json}) WITH (MessageId uniqueidentifier '$.MessageId') item
                """, token);
            db.HostLogSecurityReferences.AddRange(ids.Select(item => new HostLogSecurityReference { DeliveryId = item.DeliveryId, AgentId = agent, MessageId = item.MessageId }));
            await db.SaveChangesAsync(token);
            Guid last = await db.HostLogSecurityReferences.OrderBy(x => x.DeliveryId).Select(x => x.DeliveryId).LastAsync(token);
            HostLogRetention retention = new(factory, new ReceiptClientFactory([last]));
            Assert.AreEqual(1L, await retention.CountAsync(cutoff, token));
            Assert.AreEqual(500, await db.HostLogSecurityReferences.CountAsync(token));
        }, context.CancellationToken);

    private sealed class ReceiptClientFactory(Guid[]? completed = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new EmptyReceiptHandler(completed ?? [])) { BaseAddress = new Uri("http://security/") };
    }
    private sealed class EmptyReceiptHandler(Guid[] completed) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(completed) });
    }
}
