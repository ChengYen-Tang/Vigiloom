using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class TraceSchemaTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Traces_PreserveProtocolIdsAndPreventWrongContextAndDestructiveRollback() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService first = new(new ServiceCandidate(source.Id, "one", "prod", "One", now), now);
            MonitoredService second = new(new ServiceCandidate(source.Id, "two", "prod", "Two", now), now);
            byte[] traceId = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
            byte[] spanId = Enumerable.Range(0, 8).Select(i => (byte)(i + 1)).ToArray();
            long contextId;
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Sources.Add(source); db.Services.AddRange(first, second);
                TraceContext resource = new() { ServiceId = first.Id, ResourcePayload = [1], ScopePayload = [2], ResourceSchemaUrl = "r", ScopeSchemaUrl = "s" };
                db.TraceSpans.Add(new TraceSpan { ServiceId = first.Id, Context = resource, StartedAt = now, EndedAt = now,
                    ReceivedAt = now, TraceId = traceId, SpanId = spanId, SpanPayload = [3] });
                await db.SaveChangesAsync(token);
                contextId = resource.RowId;
                string prior = (await db.Database.GetAppliedMigrationsAsync(token))
                    .Single(x => x.EndsWith("_CompressMetricPoints", StringComparison.Ordinal));
                IMigrator migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync(prior, token);
                Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.partitions WHERE object_id = OBJECT_ID('service.TraceSpans') AND index_id > 0 AND data_compression_desc <> 'NONE'").SingleAsync(token));
                Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.partitions WHERE object_id = OBJECT_ID('service.TraceContexts') AND index_id > 0 AND data_compression_desc <> 'NONE'").SingleAsync(token));
                await migrator.MigrateAsync(null, token);
                Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.partitions WHERE object_id = OBJECT_ID('service.TraceSpans') AND index_id > 0 AND data_compression_desc <> 'PAGE'").SingleAsync(token));
                Assert.AreEqual(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM sys.partitions WHERE object_id = OBJECT_ID('service.TraceContexts') AND index_id > 0 AND data_compression_desc <> 'PAGE'").SingleAsync(token));
            }
            await using (ServiceObservabilityDbContext db = new(options))
            {
                TraceSpan saved = await db.TraceSpans.AsNoTracking().Include(x => x.Context).SingleAsync(token);
                CollectionAssert.AreEqual(traceId, saved.TraceId);
                CollectionAssert.AreEqual(spanId, saved.SpanId);
                CollectionAssert.AreEqual(new byte[] { 3 }, saved.SpanPayload);
                Assert.AreEqual(now, saved.StartedAt);
                Assert.AreEqual(contextId, saved.ContextId);
                Assert.AreEqual("r", saved.Context.ResourceSchemaUrl);
                CollectionAssert.AreEqual(new byte[] { 1 }, saved.Context.ResourcePayload);
                db.TraceSpans.Add(new TraceSpan { ServiceId = second.Id, ContextId = contextId, StartedAt = now, EndedAt = now,
                    ReceivedAt = now, TraceId = traceId, SpanId = spanId, SpanPayload = [3] });
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
            }
            TraceHistory history = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            Assert.HasCount(1, (await history.QueryAsync(first.Id, now.AddMinutes(-1), now.AddMinutes(1), 1, token, traceId)).Items);
            Assert.IsEmpty((await history.QueryAsync(second.Id, now.AddMinutes(-1), now.AddMinutes(1), 1, token, traceId)).Items);
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => history.QueryAsync(first.Id, now.AddDays(-32), now, 1, token));
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => history.QueryAsync(first.Id, now.AddMinutes(-1), now.AddMinutes(1), 1, token, new byte[16]));
            await using (ServiceObservabilityDbContext db = new(options))
                await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => db.GetService<IMigrator>().MigrateAsync("20261104030858_LogObservedTime", token));
            await using ServiceObservabilityDbContext verify = new(options);
            Assert.AreEqual(1, await verify.TraceSpans.CountAsync(token));
        }, context.CancellationToken);
}
