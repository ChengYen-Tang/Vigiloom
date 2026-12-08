using Google.Protobuf;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Rollups;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class MetricRollupMaterializerTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task MaterializationIsRepeatableAndRollsBackFailedReplacement() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            ServiceSource source = new("monitor", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "test", "prod", "Test", now), start.AddMinutes(-5));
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
            resource.Resource.Attributes.Add(new KeyValue { Key = "test.compression", Value = new AnyValue { StringValue = new string('a', 256) } });
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            MetricIngestion ingest = new(factory);
            MetricRollupMaterializer materializer = new(factory);
            Metric Gauge(int seconds, long value) => new() { Name = "load", Gauge = new Gauge { DataPoints = {
                new NumberDataPoint { TimeUnixNano = (ulong)start.AddSeconds(seconds).ToUnixTimeMilliseconds() * 1_000_000, AsInt = value } } } };
            Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, resource, new ScopeMetrics(), Gauge(1, 3), token));
            Assert.AreEqual(MetricRollupStatus.Complete, await materializer.MaterializeAsync(service.Id, start, token));
            Assert.AreEqual(MetricRollupStatus.Current, await materializer.MaterializeAsync(service.Id, start, token));
            Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, resource, new ScopeMetrics(), Gauge(2, 8), token));
            Assert.AreEqual(MetricRollupStatus.Complete, await materializer.MaterializeAsync(service.Id, start, token));
            await using (ServiceObservabilityDbContext verify = new(options))
            {
                Domain.Telemetry.MetricRollupWindow window = await verify.MetricRollupWindows.SingleAsync(token);
                Assert.AreEqual(2L, window.InputRevision);
                Assert.AreEqual(window.InputRevision, window.ProjectedRevision);
                Assert.IsTrue(window.IsComplete);
                Domain.Telemetry.MetricRollupSeries? series = await verify.MetricRollupSeries.SingleAsync(token);
                Assert.IsFalse(series.RequiresRaw);
                Assert.AreEqual(MetricRollupStorage.CompressedVersion, series.ResultVersion);
                Assert.IsNotNull(series.UncompressedPayloadBytes);
                ResourceMetrics result = ResourceMetrics.Parser.ParseFrom(MetricRollupStorage.Decode(series.ResultVersion, series.ResultPayload!, series.UncompressedPayloadBytes));
                Assert.AreEqual(8L, result.ScopeMetrics.Single().Metrics.Single().Gauge.DataPoints.Single().AsInt);
            }
            Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, resource, new ScopeMetrics(), Gauge(3, 12), token));
            await using (ServiceObservabilityDbContext fault = new(options))
                await fault.Database.ExecuteSqlRawAsync("ALTER TABLE [service].[MetricRollupSeries] WITH NOCHECK ADD CONSTRAINT [CK_TestRollupFailure] CHECK ([Mode] <> 1)", token);
            DbUpdateException failure = await Assert.ThrowsAsync<DbUpdateException>(() => materializer.MaterializeAsync(service.Id, start, token));
            SqlException sql = Assert.IsInstanceOfType<SqlException>(failure.InnerException);
            Assert.AreEqual(547, sql.Number);
            Assert.Contains("CK_TestRollupFailure", sql.Message);
            await using (ServiceObservabilityDbContext verify = new(options))
            {
                Domain.Telemetry.MetricRollupWindow window = await verify.MetricRollupWindows.SingleAsync(token);
                Assert.AreEqual(3L, window.InputRevision);
                Assert.AreEqual(2L, window.ProjectedRevision);
                Domain.Telemetry.MetricRollupSeries? saved = await verify.MetricRollupSeries.SingleAsync(token);
                Assert.AreEqual(8L, ResourceMetrics.Parser.ParseFrom(MetricRollupStorage.Decode(saved.ResultVersion, saved.ResultPayload!, saved.UncompressedPayloadBytes)).ScopeMetrics.Single().Metrics.Single().Gauge.DataPoints.Single().AsInt);
            }
            await using (ServiceObservabilityDbContext legacy = new(options))
            {
                await legacy.Database.ExecuteSqlRawAsync("ALTER TABLE [service].[MetricRollupSeries] DROP CONSTRAINT [CK_TestRollupFailure]", token);
                await legacy.MetricRollupWindows.ExecuteDeleteAsync(token);
                Assert.AreEqual(3, await legacy.MetricPoints.CountAsync(token));
            }
            // Pre-revision raw data can be materialized when an explicit historical window is discovered.
            Assert.AreEqual(MetricRollupStatus.Complete, await materializer.MaterializeAsync(service.Id, start, token));
            await using (ServiceObservabilityDbContext backfill = new(options))
            {
                Domain.Telemetry.MetricRollupSeries? saved = await backfill.MetricRollupSeries.SingleAsync(token);
                Assert.AreEqual(12L, ResourceMetrics.Parser.ParseFrom(MetricRollupStorage.Decode(saved.ResultVersion, saved.ResultPayload!, saved.UncompressedPayloadBytes)).ScopeMetrics.Single().Metrics.Single().Gauge.DataPoints.Single().AsInt);
                Assert.AreEqual(1L, (await backfill.MetricRollupWindows.SingleAsync(token)).InputRevision);
                Domain.Telemetry.MetricRollupWindow? window = await backfill.MetricRollupWindows.SingleAsync(token);
                window.ProjectionVersion = 1;
                await backfill.SaveChangesAsync(token);
            }
            // An older algorithm result with raw data is rebuilt with the current algorithm.
            Assert.AreEqual(MetricRollupStatus.Complete, await materializer.MaterializeAsync(service.Id, start, token));
            await using (ServiceObservabilityDbContext future = new(options))
            {
                Domain.Telemetry.MetricRollupWindow? window = await future.MetricRollupWindows.SingleAsync(token);
                Assert.AreEqual(MetricRollupMaterializer.ProjectionVersion, window.ProjectionVersion);
                window.ProjectionVersion = 3;
                await future.SaveChangesAsync(token);
            }
            Assert.AreEqual(MetricRollupStatus.VersionUnsupported, await materializer.MaterializeAsync(service.Id, start, token));
            await using (ServiceObservabilityDbContext pruned = new(options))
            {
                Domain.Telemetry.MetricRollupWindow? window = await pruned.MetricRollupWindows.SingleAsync(token);
                window.ProjectionVersion = 1;
                window.RawPruned = true;
                await pruned.SaveChangesAsync(token);
            }
            Assert.AreEqual(MetricRollupStatus.RawPruned, await materializer.MaterializeAsync(service.Id, start, token));
            await using (ServiceObservabilityDbContext retained = new(options))
            {
                Assert.AreEqual(1, (await retained.MetricRollupWindows.SingleAsync(token)).ProjectionVersion);
                Domain.Telemetry.MetricRollupSeries? saved = await retained.MetricRollupSeries.SingleAsync(token);
                Assert.AreEqual(12L, ResourceMetrics.Parser.ParseFrom(MetricRollupStorage.Decode(saved.ResultVersion, saved.ResultPayload!, saved.UncompressedPayloadBytes)).ScopeMetrics.Single().Metrics.Single().Gauge.DataPoints.Single().AsInt);
            }
            Assert.AreEqual(MetricRollupStatus.WindowOpen, await materializer.MaterializeAsync(service.Id, start.AddDays(1), token));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task CumulativeHistogramMaterializesThroughSql() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync( async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            ServiceSource source = new("monitor", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "test", "prod", "Test", now), start.AddMinutes(-5));
            await using (ServiceObservabilityDbContext setup = new(options))
            {
                await setup.Database.MigrateAsync(token);
                setup.Sources.Add(source); setup.Services.Add(service); await setup.SaveChangesAsync(token);
            }
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "test" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            ulong epoch = (ulong)start.AddSeconds(-10).ToUnixTimeMilliseconds() * 1_000_000;
            HistogramDataPoint first = new()
            { StartTimeUnixNano = epoch, TimeUnixNano = (ulong)start.AddSeconds(1).ToUnixTimeMilliseconds() * 1_000_000,
                Count = 1, ExplicitBounds = { 5 }, BucketCounts = { 1, 0 } };
            HistogramDataPoint last = new()
            { StartTimeUnixNano = epoch, TimeUnixNano = (ulong)start.AddSeconds(2).ToUnixTimeMilliseconds() * 1_000_000,
                Count = 3, Sum = 8, Min = 1, Max = 6, ExplicitBounds = { 5 }, BucketCounts = { 2, 1 } };
            Metric metric = new()
            { Name = "latency", Histogram = new Histogram { AggregationTemporality = AggregationTemporality.Cumulative,
                DataPoints = { first, last } } };
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            Assert.AreEqual(MetricIngestionStatus.Accepted, await new MetricIngestion(factory).WriteAsync(source.Id, resource, new ScopeMetrics(), metric, token));
            Assert.AreEqual(MetricRollupStatus.Complete, await new MetricRollupMaterializer(factory).MaterializeAsync(service.Id, start, token));
            await using ServiceObservabilityDbContext verify = new(options);
            Domain.Telemetry.MetricRollupSeries? series = await verify.MetricRollupSeries.SingleAsync(token);
            Assert.AreEqual(Vigiloom.Observability.Domain.Telemetry.MetricRollupMode.CumulativeHistogramSnapshots, series.Mode);
            Assert.IsFalse(series.RequiresRaw);
            Google.Protobuf.Collections.RepeatedField<HistogramDataPoint> points = ResourceMetrics.Parser.ParseFrom(MetricRollupStorage.Decode(series.ResultVersion, series.ResultPayload!, series.UncompressedPayloadBytes)).ScopeMetrics.Single().Metrics.Single().Histogram.DataPoints;
            CollectionAssert.AreEqual(new ulong[] { 1, 3 }, points.Select(x => x.Count).ToArray());
            CollectionAssert.AreEqual(new ulong[] { 2, 1 }, points[1].BucketCounts.ToArray());
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task UnknownPointIsPersistedAsIncompleteAndCannotAppearClean() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync( async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            ServiceSource source = new("monitor", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "test", "prod", "Test", now), start.AddMinutes(-5));
            await using (ServiceObservabilityDbContext setup = new(options))
            {
                await setup.Database.MigrateAsync(token); setup.Sources.Add(source); setup.Services.Add(service); await setup.SaveChangesAsync(token);
            }
            NumberDataPoint point = new() { TimeUnixNano = (ulong)start.AddSeconds(1).ToUnixTimeMilliseconds() * 1_000_000, AsInt = 3 };
            NumberDataPoint extended = NumberDataPoint.Parser.ParseFrom(point.ToByteArray().Concat(new byte[] { 0xa0, 0x06, 0x01 }).ToArray());
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "test" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node-a" } });
            Metric metric = new() { Name = "load", Gauge = new Gauge { DataPoints = { extended } } };
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            Assert.AreEqual(MetricIngestionStatus.Accepted, await new MetricIngestion(factory).WriteAsync(source.Id, resource, new ScopeMetrics(), metric, token));
            MetricRollupMaterializer materializer = new(factory);
            Assert.AreEqual(MetricRollupStatus.Incomplete, await materializer.MaterializeAsync(service.Id, start, token));
            await using ServiceObservabilityDbContext verify = new(options);
            Assert.IsFalse((await verify.MetricRollupWindows.SingleAsync(token)).IsComplete);
            Domain.Telemetry.MetricRollupSeries series = await verify.MetricRollupSeries.SingleAsync(token);
            Assert.IsTrue(series.RequiresRaw);
            Assert.IsNotNull(series.InstanceId);
            Assert.IsTrue(await verify.Instances.AnyAsync(x => x.Id == series.InstanceId && x.ServiceId == service.Id, token));
            Assert.AreEqual(1, await verify.MetricPoints.CountAsync(token));
        }, context.CancellationToken);
}
