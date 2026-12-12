using Vigiloom.Contracts.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using System.Data.Common;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class CollectorSchemaTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task CollectorAdministration_UsesVersionsAndRollsBackAuditFailures() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DbContextOptions<OperationsDbContext> operations = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource monitor = new("monitor", new byte[32], now);
            ServiceSource business = new("business", new byte[32], now);
            ServiceSource other = new("other", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(monitor.Id, "collector", "monitoring", "Collector", now), now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.AddRange(monitor, business, other); db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            Guid actor = Guid.CreateVersion7();
            CollectorAdministration admin = new(factory, new OperationAuditWriter());
            CollectorAdministration failing = new(factory, new FailingAudit());
            await Assert.ThrowsAsync<ArgumentException>(() => admin.RegisterAsync("collector", service.Id, false, actor, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.RegisterAsync("collector", service.Id, true, actor, token));
            Assert.IsEmpty(await admin.ListAsync(1, token));
            CollectorChangeResult? registered = await admin.RegisterAsync("collector", service.Id, true, actor, token);
            Assert.AreEqual(CollectorChangeStatus.Updated, registered.Status);
            Guid id = registered.CollectorId!.Value;
            Assert.AreEqual(CollectorChangeStatus.Conflict, (await admin.RegisterAsync("duplicate", service.Id, true, actor, token)).Status);
            CollectorSummary before = (await admin.ListAsync(1, token)).Single();
            Assert.AreEqual(CollectorChangeStatus.SourceUnavailable, await admin.SetRouteAsync(id, monitor.Id, before.Version, "monitor", true, actor, token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.SetRouteAsync(id, business.Id, before.Version, "otlp_http/a", true, actor, token));
            Assert.IsEmpty(await admin.RoutesAsync(id, token));
            Assert.AreEqual(before.Version, (await admin.ListAsync(1, token)).Single().Version);
            CollectorChangeStatus[] races = await Task.WhenAll(admin.SetRouteAsync(id, business.Id, before.Version, "otlp_http/a", true, actor, token),
                admin.SetRouteAsync(id, other.Id, before.Version, "otlp_http/b", true, actor, token));
            Assert.HasCount(1, races.Where(x => x == CollectorChangeStatus.Updated));
            Assert.HasCount(1, races.Where(x => x == CollectorChangeStatus.Conflict));
            CollectorRouteSummary route = (await admin.RoutesAsync(id, token)).Single();
            CollectorSummary current = (await admin.ListAsync(1, token)).Single();
            Assert.AreNotEqual(before.Version, current.Version);
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.SetRouteAsync(id, route.SourceId, current.Version, null, false, actor, token));
            Assert.HasCount(1, await admin.RoutesAsync(id, token));
            Assert.AreEqual(current.Version, (await admin.ListAsync(1, token)).Single().Version);
            Assert.AreEqual(CollectorChangeStatus.Updated, await admin.SetRouteAsync(id, route.SourceId, current.Version, null, false, actor, token));
            Assert.IsEmpty(await admin.RoutesAsync(id, token));
            OperationAuditQuery query = new(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
            OperationAuditPage history = await new OperationAuditQueryService(new PooledDbContextFactory<OperationsDbContext>(operations)).QueryCollectorsAsync(query, token);
            Assert.HasCount(3, history.Items);
            Assert.AreSequenceEqual(new[] { CollectorAction.Registered, CollectorAction.RouteAdded, CollectorAction.RouteRemoved },
                history.Items.Select(x => x.Collector!.Action).ToArray(), SequenceOrder.InAnyOrder);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task CollectorMappings_EnforceIdentityAndExactExporterKeys() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource monitorA = new("monitor A", new byte[32], now);
            ServiceSource monitorB = new("monitor B", new byte[32], now);
            ServiceSource business = new("business", new byte[32], now);
            ServiceSource another = new("another", new byte[32], now);
            MonitoredService serviceA = new(new ServiceCandidate(monitorA.Id, "collector", "prod", "A", now), now);
            MonitoredService serviceB = new(new ServiceCandidate(monitorB.Id, "collector", "prod", "B", now), now);
            CollectorRegistration first = new("first", serviceA.Id, now);
            CollectorRegistration second = new("second", serviceB.Id, now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Sources.AddRange(monitorA, monitorB, business, another);
                db.Services.AddRange(serviceA, serviceB);
                db.Collectors.AddRange(first, second);
                db.CollectorRoutes.AddRange(new CollectorRoute(first.Id, business.Id, "otlp_http/a"),
                    new CollectorRoute(first.Id, another.Id, "otlp_http/a "), new CollectorRoute(second.Id, business.Id, "otlp_http/a"));
                await db.SaveChangesAsync(token);
                Assert.AreEqual(7, first.Id.Version);
                Assert.HasCount(8, first.Version);
            }
            await using (ServiceObservabilityDbContext db = new(options))
            {
                Assert.AreEqual(3, await db.CollectorRoutes.CountAsync(token));
                db.Collectors.Add(new CollectorRegistration("duplicate", serviceA.Id, now));
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
            }
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.CollectorRoutes.Add(new CollectorRoute(second.Id, another.Id, "otlp_http/a"));
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
            }
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.CollectorRoutes.Add(new CollectorRoute(Guid.CreateVersion7(), another.Id, "missing"));
                await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(token));
            }
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Collectors.Remove(await db.Collectors.SingleAsync(x => x.Id == first.Id, token));
                await db.SaveChangesAsync(token);
                Assert.AreEqual(1, await db.CollectorRoutes.CountAsync(token));
                Assert.AreEqual(2, await db.Services.CountAsync(token));
            }
        }, context.CancellationToken);

    private sealed class FailingAudit : IOperationAuditWriter<OperationAudit>
    {
        public async Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit entry, CancellationToken token)
        {
            await new OperationAuditWriter().AppendAsync(connection, transaction, entry, token);
            throw new InvalidOperationException("Injected failure after audit insertion.");
        }
    }
}
