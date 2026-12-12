using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.SqlClient;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class MetricWindowRevisionTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task CoordinatorMaterializesClosedWindowsAndRevisitsLateData() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset current = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300);
            DateTimeOffset closed = current.AddMinutes(-10);
            ServiceSource source = new("monitor", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "test", "prod", "Test", now), now.AddHours(-1));
            await using (ServiceObservabilityDbContext setup = new(options))
            {
                await setup.Database.MigrateAsync(token);
                setup.Sources.Add(source); setup.Services.Add(service);
                setup.MetricRollupWindows.Add(new MetricRollupWindow { ServiceId = service.Id, WindowStart = current.AddMinutes(5), InputRevision = 1 });
                await setup.SaveChangesAsync(token);
            }
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "test" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            MetricIngestion ingestion = new(factory);
            MetricRollupCoordinator coordinator = new(factory, new MetricRollupMaterializer(factory),
                new MetricWindowBackfill(factory, NullLogger<MetricWindowBackfill>.Instance), NullLogger<MetricRollupCoordinator>.Instance);
            Metric Gauge(DateTimeOffset time, long value) => new() { Name = "gauge", Gauge = new Gauge { DataPoints = {
                new NumberDataPoint { TimeUnixNano = (ulong)time.ToUnixTimeMilliseconds() * 1_000_000, AsInt = value } } } };
            Assert.AreEqual(MetricIngestionStatus.Accepted, await ingestion.WriteAsync(source.Id, resource, new ScopeMetrics(), Gauge(closed.AddMinutes(1), 1), token));
            await coordinator.RunAsync(token);
            await using (ServiceObservabilityDbContext verify = new(options))
            {
                MetricRollupWindow[] windows = await verify.MetricRollupWindows.OrderBy(x => x.WindowStart).ToArrayAsync(token);
                Assert.HasCount(2, windows);
                Assert.AreEqual(1L, windows[0].ProjectedRevision);
                Assert.IsTrue(windows[0].IsComplete);
                Assert.IsNull(windows[1].ProjectedRevision);
                Assert.AreEqual(1, await verify.MetricPoints.CountAsync(token));
            }
            Assert.AreEqual(MetricIngestionStatus.Accepted, await ingestion.WriteAsync(source.Id, resource, new ScopeMetrics(), Gauge(closed.AddMinutes(2), 3), token));
            await coordinator.RunAsync(token);
            await using ServiceObservabilityDbContext final = new(options);
            MetricRollupWindow updated = await final.MetricRollupWindows.SingleAsync(x => x.WindowStart == closed, token);
            Assert.AreEqual(2L, updated.InputRevision);
            Assert.AreEqual(2L, updated.ProjectedRevision);
            Assert.AreEqual(2, await final.MetricPoints.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task BackfillDiscoversLegacyDeltaBoundariesAndIsRepeatable() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset boundary = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-5);
            ulong nanos = (ulong)boundary.ToUnixTimeSeconds() * 1_000_000_000;
            ServiceSource source = new("monitor", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "test", "prod", "Test", now), now.AddHours(-1));
            await using (ServiceObservabilityDbContext setup = new(options))
            {
                await setup.Database.MigrateAsync(token);
                setup.Sources.Add(source); setup.Services.Add(service);
                await setup.SaveChangesAsync(token);
            }
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "test" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            Metric metric = new()
            { Name = "counter", Sum = new Sum { AggregationTemporality = AggregationTemporality.Delta,
                DataPoints = { new NumberDataPoint { StartTimeUnixNano = nanos - 10, TimeUnixNano = nanos, AsInt = 1 },
                    new NumberDataPoint { StartTimeUnixNano = nanos, TimeUnixNano = nanos + 1, AsInt = 2 } } } };
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            Assert.AreEqual(MetricIngestionStatus.Accepted, await new MetricIngestion(factory).WriteAsync(source.Id, resource, new ScopeMetrics(), metric, token));
            await using (ServiceObservabilityDbContext legacy = new(options))
            {
                await legacy.MetricRollupWindows.ExecuteDeleteAsync(token);
                MetricContext? contextRow = await legacy.MetricContexts.SingleAsync(token);
                contextRow.WindowsTracked = false;
                await legacy.SaveChangesAsync(token);
                await legacy.Database.ExecuteSqlRawAsync("ALTER TABLE [service].[MetricContexts] ADD CONSTRAINT [CK_TestBackfillFailure] CHECK ([WindowsTracked] = 0)", token);
            }
            MetricWindowBackfill backfill = new(factory, NullLogger<MetricWindowBackfill>.Instance);
            await backfill.RunAsync(token);
            await using (ServiceObservabilityDbContext failed = new(options))
            {
                Assert.AreEqual(0, await failed.MetricRollupWindows.CountAsync(token));
                Assert.IsFalse((await failed.MetricContexts.SingleAsync(token)).WindowsTracked);
                await failed.Database.ExecuteSqlRawAsync("ALTER TABLE [service].[MetricContexts] DROP CONSTRAINT [CK_TestBackfillFailure]", token);
            }
            await backfill.RunAsync(token);
            await backfill.RunAsync(token);
            await using ServiceObservabilityDbContext verify = new(options);
            MetricRollupWindow[] windows = await verify.MetricRollupWindows.OrderBy(x => x.WindowStart).ToArrayAsync(token);
            Assert.HasCount(2, windows);
            Assert.AreEqual(boundary.AddMinutes(-5), windows[0].WindowStart);
            Assert.AreEqual(boundary, windows[1].WindowStart);
            Assert.IsTrue(windows.All(x => x.InputRevision == 1));
            Assert.IsTrue((await verify.MetricContexts.SingleAsync(token)).WindowsTracked);
            Assert.AreEqual(2, await verify.MetricPoints.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task ConcurrentWritesToSameWindowDoNotLoseARevision() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("monitor", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "test", "prod", "Test", now), now.AddHours(-1));
            await using (ServiceObservabilityDbContext setup = new(options))
            {
                await setup.Database.MigrateAsync(token);
                setup.Sources.Add(source);
                setup.Services.Add(service);
                await setup.SaveChangesAsync(token);
            }
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "test" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            Metric metric = new()
            { Name = "gauge", Gauge = new Gauge { DataPoints = {
                new NumberDataPoint { TimeUnixNano = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000, AsInt = 1 } } } };
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            MetricIngestion ingestion = new(factory);
            MetricIngestionStatus[] results = await Task.WhenAll(ingestion.WriteAsync(source.Id, resource, new ScopeMetrics(), metric, token),
                ingestion.WriteAsync(source.Id, resource, new ScopeMetrics(), metric, token));
            Assert.IsTrue(results.All(x => x == MetricIngestionStatus.Accepted));
            await using ServiceObservabilityDbContext check = new(options);
            Assert.AreEqual(2L, (await check.MetricRollupWindows.SingleAsync(token)).InputRevision);
            Assert.AreEqual(2, await check.MetricPoints.CountAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task MetricBatchAtomicallyTracksWindowsAndRejectsPrunedHistory() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset boundary = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300);
            ulong nanos = (ulong)boundary.ToUnixTimeSeconds() * 1_000_000_000;
            ServiceSource source = new("monitor", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "test", "prod", "Test", now), now.AddHours(-1));
            await using (ServiceObservabilityDbContext setup = new(options))
            {
                await setup.Database.MigrateAsync(token);
                setup.Sources.Add(source);
                setup.Services.Add(service);
                await setup.SaveChangesAsync(token);
            }
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "test" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            ScopeMetrics scope = new();
            scope.Metrics.Add(new Metric { Name = "gauge", Gauge = new Gauge { DataPoints = {
                new NumberDataPoint { TimeUnixNano = nanos, AsInt = 1 },
                new NumberDataPoint { TimeUnixNano = nanos + 1, AsInt = 2 } } } });
            scope.Metrics.Add(new Metric { Name = "counter", Sum = new Sum { AggregationTemporality = AggregationTemporality.Delta,
                DataPoints = { new NumberDataPoint { StartTimeUnixNano = nanos - 1, TimeUnixNano = nanos, AsInt = 1 },
                    new NumberDataPoint { StartTimeUnixNano = nanos, TimeUnixNano = nanos + 1, AsInt = 1 } } } });
            resource.ScopeMetrics.Add(scope);
            ExportMetricsServiceRequest request = new() { ResourceMetrics = { resource } };
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            MetricExport export = new(factory, new Fixtures.RecordingCandidateObserver());
            Assert.AreEqual(ExportStatus.Complete, (await export.WriteAsync(source.Id, request, token)).Status);
            await using (ServiceObservabilityDbContext projected = new(options))
            {
                foreach (MetricRollupWindow? window in await projected.MetricRollupWindows.ToArrayAsync(token))
                {
                    window.ProjectedRevision = window.InputRevision;
                    window.ProjectionVersion = 1;
                    window.ProjectedAt = now;
                    window.IsComplete = true;
                }
                await projected.SaveChangesAsync(token);
            }
            Assert.AreEqual(ExportStatus.Complete, (await export.WriteAsync(source.Id, request, token)).Status);
            await using (ServiceObservabilityDbContext verify = new(options))
            {
                MetricRollupWindow[]? windows = await verify.MetricRollupWindows.OrderBy(x => x.WindowStart).ToArrayAsync(token);
                Assert.HasCount(2, windows);
                Assert.AreEqual(boundary.AddMinutes(-5), windows[0].WindowStart);
                Assert.AreEqual(boundary, windows[1].WindowStart);
                Assert.IsTrue(windows.All(x => x.InputRevision == 2));
                Assert.IsTrue(windows.All(x => x.ProjectedRevision == 1));
                Assert.AreEqual(8, await verify.MetricPoints.CountAsync(token));
                windows[0].ProjectedRevision = 2;
                windows[0].ProjectionVersion = 1;
                windows[0].ProjectedAt = now;
                windows[0].IsComplete = true;
                windows[0].RawPruned = true;
                await verify.SaveChangesAsync(token);
            }
            ExportResult rejected = await export.WriteAsync(source.Id, request, token);
            Assert.AreEqual(ExportStatus.Partial, rejected.Status);
            Assert.AreEqual(4L, rejected.Rejected);
            Assert.IsTrue(rejected.MetricWindowPruned);
            await using (ServiceObservabilityDbContext check = new(options))
            {
                Assert.AreEqual(8, await check.MetricPoints.CountAsync(token));
                Assert.IsTrue((await check.MetricRollupWindows.ToArrayAsync(token)).All(x => x.InputRevision == 2));
                await check.Database.ExecuteSqlRawAsync("ALTER TABLE [service].[MetricPoints] WITH NOCHECK ADD CONSTRAINT [CK_TestMetricRevisionFailure] CHECK ([Kind] <> 1)", token);
                MetricRollupWindow? old = await check.MetricRollupWindows.SingleAsync(x => x.WindowStart == boundary.AddMinutes(-5), token);
                old.RawPruned = false;
                await check.SaveChangesAsync(token);
            }
            DbUpdateException failure = await Assert.ThrowsAsync<DbUpdateException>(() => export.WriteAsync(source.Id, request, token));
            SqlException sql = Assert.IsInstanceOfType<SqlException>(failure.InnerException);
            Assert.AreEqual(547, sql.Number);
            Assert.Contains("CK_TestMetricRevisionFailure", sql.Message);
            await using ServiceObservabilityDbContext final = new(options);
            Assert.AreEqual(8, await final.MetricPoints.CountAsync(token));
            Assert.IsTrue((await final.MetricRollupWindows.ToArrayAsync(token)).All(x => x.InputRevision == 2));
        }, context.CancellationToken);
}
