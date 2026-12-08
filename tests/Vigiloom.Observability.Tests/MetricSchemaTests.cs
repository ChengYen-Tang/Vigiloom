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
public sealed class MetricSchemaTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task MetricNameLookup_UpgradePreservesHistoricalPayload() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "collector", "prod", "Collector", now), now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.GetService<IMigrator>().MigrateAsync("20261104045143_SourceCredentialVersion", token);
                // Seed only columns available before the metric-name migration.
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Sources] ([Id],[Name],[Verifier],[CreatedAt],[UpdatedAt]) VALUES ({source.Id},{source.Name},{source.Verifier},{now},{now})", token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Services] ([Id],[SourceId],[CandidateId],[ServiceKey],[ServiceNamespace],[Environment],[DisplayName],[ApprovedAt],[CreatedAt],[UpdatedAt],[IsPublic]) VALUES ({service.Id},{service.SourceId},{service.CandidateId},{service.ServiceKey},{service.ServiceNamespace},{service.Environment},{service.DisplayName},{service.ApprovedAt},{service.CreatedAt},{service.UpdatedAt},{false})", token);
                byte[] payload = [1, 2, 3];
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[MetricContexts] ([ServiceId],[ResourcePayload],[ScopePayload],[MetricPayload],[ResourceSchemaUrl],[ScopeSchemaUrl]) VALUES ({service.Id},{payload},{payload},{payload},{""},{""})", token);
                await db.Database.MigrateAsync(token);
            }
            await using ServiceObservabilityDbContext check = new(options);
            MetricContext saved = await check.MetricContexts.SingleAsync(token);
            Assert.IsNull(saved.MetricName);
            Assert.IsNull(saved.MetricNameBytes);
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, saved.MetricPayload);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Metrics_PreservePayloadAndRejectCrossServiceContextAndUnsafeRollback() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService first = new(new ServiceCandidate(source.Id, "one", "prod", "One", now), now);
            MonitoredService second = new(new ServiceCandidate(source.Id, "two", "prod", "Two", now), now);
            long contextId;
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Sources.Add(source); db.Services.AddRange(first, second);
                MetricContext shared = new() { ServiceId = first.Id, ResourcePayload = [1], ScopePayload = [2], MetricPayload = [3], ResourceSchemaUrl = "r", ScopeSchemaUrl = "s" };
                db.MetricPoints.Add(new MetricPoint { ServiceId = first.Id, Context = shared, OccurredAt = now, ReceivedAt = now, Kind = 1, PointPayload = [4] });
                await db.SaveChangesAsync(token);
                contextId = shared.RowId;
            }
            await using (ServiceObservabilityDbContext db = new(options))
            {
                MetricPoint saved = await db.MetricPoints.Include(x => x.Context).SingleAsync(token);
                CollectionAssert.AreEqual(new byte[] { 3 }, saved.Context.MetricPayload);
                CollectionAssert.AreEqual(new byte[] { 4 }, saved.PointPayload);
                db.MetricPoints.Add(new MetricPoint { ServiceId = second.Id, ContextId = contextId, OccurredAt = now, ReceivedAt = now, Kind = 1, PointPayload = [4] });
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
            }
            MetricHistory history = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            Assert.HasCount(1, (await history.QueryAsync(first.Id, now.AddMinutes(-1), now.AddMinutes(1), 1, token)).Items);
            Assert.IsEmpty((await history.QueryAsync(second.Id, now.AddMinutes(-1), now.AddMinutes(1), 1, token)).Items);
            await Assert.ThrowsExactlyAsync<ArgumentException>(() => history.QueryAsync(first.Id, now.AddDays(-32), now, 1, token));
            await using (ServiceObservabilityDbContext db = new(options))
                await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => db.GetService<IMigrator>().MigrateAsync("20261104031155_TelemetryTraces", token));
            await using ServiceObservabilityDbContext check = new(options);
            Assert.AreEqual(1, await check.MetricPoints.CountAsync(token));
        }, context.CancellationToken);
}
