using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class MetricIngestionTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task MetricNameLookup_PreservesLongNamesAndDistinguishesExactNames() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = new(new ServiceCandidate(false, "collector", "prod", "Collector", now), now.AddMinutes(-1));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "collector" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            MetricIngestion ingest = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            ulong timestamp = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000;
            foreach (string? name in new[] { "cpu", "cpu ", "CPU", new string('x', 257) })
            {
                Metric metric = new() { Name = name, Gauge = new Gauge { DataPoints = { new NumberDataPoint { TimeUnixNano = timestamp, AsDouble = 1 } } } };
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(service.Id, resource, new ScopeMetrics(), metric, token));
            }
            await using ServiceObservabilityDbContext check = new(options);
            byte[] exact = System.Text.Encoding.Unicode.GetBytes("cpu");
            Domain.Telemetry.MetricContext[] names = await check.MetricContexts.Where(x => x.ServiceId == service.Id && x.MetricNameBytes == exact).ToArrayAsync(token);
            Assert.HasCount(1, names);
            Assert.AreEqual("cpu", Metric.Parser.ParseFrom(names[0].MetricPayload).Name);
            Domain.Telemetry.MetricContext longName = await check.MetricContexts.SingleAsync(x => x.ServiceId == service.Id && x.MetricName == null, token);
            Assert.AreEqual(new string('x', 257), Metric.Parser.ParseFrom(longName.MetricPayload).Name);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task MetricExport_SkipsUnregisteredApplicationsAndRollsBackMetricBatchOnFailure() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = new(new ServiceCandidate(false, "api", "prod", "API", now), now.AddMinutes(-1));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token); db.Services.Add(service); await db.SaveChangesAsync(token);
                await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER [service].[FailMetricBatch] ON [service].[MetricPoints] INSTEAD OF INSERT AS THROW 51009, 'test failure', 1", token);
            }
            ulong nanos = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000;
            ResourceMetrics ResourceFor(string name)
            {
                ResourceMetrics resource = new() { Resource = new Resource() };
                resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = name } });
                resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
                resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node" } });
                ScopeMetrics scope = new();
                scope.Metrics.Add(new Metric { Name = "cpu", Gauge = new Gauge { DataPoints = { new NumberDataPoint { TimeUnixNano = nanos, AsDouble = 1 } } } });
                scope.Metrics.Add(new Metric { Name = "ram", Gauge = new Gauge { DataPoints = { new NumberDataPoint { TimeUnixNano = nanos, AsDouble = 2 } } } });
                resource.ScopeMetrics.Add(scope);
                return resource;
            }
            ExportMetricsServiceRequest request = new() { ResourceMetrics = { ResourceFor("api"), ResourceFor("pending") } };
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            Fixtures.RecordingCandidateObserver candidates = new();
            MetricExport export = new(factory, candidates);
            ResourceMetrics oversized = ResourceFor("api");
            oversized.ScopeMetrics.Clear();
            ScopeMetrics largeScope = new();
            foreach (string? name in new[] { "one", "two" })
            {
                Metric metric = new() { Name = name, Gauge = new Gauge() };
                for (int i = 0; i < 5_001; i++) metric.Gauge.DataPoints.Add(new NumberDataPoint { TimeUnixNano = nanos });
                largeScope.Metrics.Add(metric);
            }
            oversized.ScopeMetrics.Add(largeScope);
            ExportMetricsServiceRequest tooMany = new() { ResourceMetrics = { oversized } };
            Assert.AreEqual(ExportStatus.Invalid, (await export.WriteAsync(false, tooMany, token)).Status);
            await using (ServiceObservabilityDbContext before = new(options))
            {
                Assert.AreEqual(0, await before.MetricPoints.CountAsync(token));
                Assert.IsEmpty(candidates.Observed);
            }
            await Assert.ThrowsAsync<DbUpdateException>(() => export.WriteAsync(false, request, token));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                Assert.AreEqual(0, await db.MetricPoints.CountAsync(token));
                Assert.AreEqual(0, await db.MetricContexts.CountAsync(token));
                Assert.AreEqual(0, await db.Instances.CountAsync(token));
                await db.Database.ExecuteSqlRawAsync("DROP TRIGGER [service].[FailMetricBatch]", token);
            }
            ExportResult result = await export.WriteAsync(false, request, token);
            Assert.AreEqual(ExportStatus.Partial, result.Status);
            Assert.AreEqual(2L, result.Rejected);
            await using ServiceObservabilityDbContext check = new(options);
            Assert.AreEqual(2, await check.MetricPoints.CountAsync(token));
            Assert.IsEmpty(candidates.Observed);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Metrics_AuthorizePersistAllTypesAndRollbackOnFailure() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ulong nanos = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000;
            MonitoredService service = new(new ServiceCandidate(false, "api", "prod", "API", now), now.AddMinutes(-1));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            ResourceMetrics resource = new() { Resource = new Resource(), SchemaUrl = "resource-schema" };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "api" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node" } });
            ScopeMetrics scope = new() { SchemaUrl = "scope-schema" };
            Metric[]? metrics =
            [
                new Metric { Name = "gauge", Gauge = new Gauge { DataPoints = { new NumberDataPoint { TimeUnixNano = nanos, AsDouble = 1.5 } } } },
                new Metric { Name = "sum", Sum = new Sum { IsMonotonic = true, DataPoints = { new NumberDataPoint { TimeUnixNano = nanos, AsInt = 2 } } } },
                new Metric { Name = "histogram", Histogram = new Histogram { DataPoints = { new HistogramDataPoint { TimeUnixNano = nanos, Count = 3 } } } },
                new Metric { Name = "exponential", ExponentialHistogram = new ExponentialHistogram { DataPoints = { new ExponentialHistogramDataPoint { TimeUnixNano = nanos, Count = 4 } } } },
                new Metric { Name = "summary", Summary = new Summary { DataPoints = { new SummaryDataPoint { TimeUnixNano = nanos, Count = 5 } } } }
            ];
            MetricIngestion ingestion = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            Metric oversized = new() { Name = "too-many", Gauge = new Gauge() };
            for (int i = 0; i < 10_001; i++) oversized.Gauge.DataPoints.Add(new NumberDataPoint { TimeUnixNano = nanos });
            Assert.AreEqual(MetricIngestionStatus.Invalid, await ingestion.WriteAsync(service.Id, resource, scope, oversized, token));
            metrics[1].Sum.DataPoints[0].StartTimeUnixNano = nanos + 1;
            Assert.AreEqual(MetricIngestionStatus.Invalid, await ingestion.WriteAsync(service.Id, resource, scope, metrics[1], token));
            metrics[1].Sum.DataPoints[0].StartTimeUnixNano = 0;
            Assert.AreEqual(MetricIngestionStatus.Unauthorized, await ingestion.WriteAsync(Guid.CreateVersion7(), resource, scope, metrics[0], token));
            metrics[0].Gauge.DataPoints[0].TimeUnixNano = (ulong)now.AddMinutes(-2).ToUnixTimeMilliseconds() * 1_000_000;
            Assert.AreEqual(MetricIngestionStatus.BeforeApproval, await ingestion.WriteAsync(service.Id, resource, scope, metrics[0], token));
            metrics[0].Gauge.DataPoints[0].TimeUnixNano = nanos;
            await using (ServiceObservabilityDbContext db = new(options))
            {
                Assert.AreEqual(0, await db.MetricPoints.CountAsync(token));
                Assert.AreEqual(0, await db.Instances.CountAsync(token));
                await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER [service].[FailMetricInsert] ON [service].[MetricPoints] INSTEAD OF INSERT AS THROW 51006, 'test failure', 1", token);
            }
            await Assert.ThrowsAsync<DbUpdateException>(() => ingestion.WriteAsync(service.Id, resource, scope, metrics[0], token));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                Assert.AreEqual(0, await db.MetricPoints.CountAsync(token));
                Assert.AreEqual(0, await db.MetricContexts.CountAsync(token));
                Assert.AreEqual(0, await db.Instances.CountAsync(token));
                await db.Database.ExecuteSqlRawAsync("DROP TRIGGER [service].[FailMetricInsert]", token);
            }
            foreach (Metric? metric in metrics)
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingestion.WriteAsync(service.Id, resource, scope, metric, token));
            await using ServiceObservabilityDbContext check = new(options);
            List<Domain.Telemetry.MetricPoint> rows = await check.MetricPoints.Include(x => x.Context).OrderBy(x => x.Kind).ToListAsync(token);
            Assert.HasCount(5, rows);
            Assert.AreSequenceEqual(new byte[] { 1, 2, 3, 4, 5 }, rows.Select(x => x.Kind).ToArray());
            Assert.AreEqual("gauge", Metric.Parser.ParseFrom(rows[0].Context.MetricPayload).Name);
            Assert.IsEmpty(Metric.Parser.ParseFrom(rows[0].Context.MetricPayload).Gauge.DataPoints);
            Assert.AreEqual(1.5, NumberDataPoint.Parser.ParseFrom(rows[0].PointPayload).AsDouble);
            Assert.IsTrue(Metric.Parser.ParseFrom(rows[1].Context.MetricPayload).Sum.IsMonotonic);
            Assert.AreEqual(2, NumberDataPoint.Parser.ParseFrom(rows[1].PointPayload).AsInt);
            Assert.AreEqual(3UL, HistogramDataPoint.Parser.ParseFrom(rows[2].PointPayload).Count);
            Assert.AreEqual(4UL, ExponentialHistogramDataPoint.Parser.ParseFrom(rows[3].PointPayload).Count);
            Assert.AreEqual(5UL, SummaryDataPoint.Parser.ParseFrom(rows[4].PointPayload).Count);
            Assert.AreEqual("scope-schema", rows[0].Context.ScopeSchemaUrl);
            Assert.IsNotNull(rows[0].InstanceId);
        }, context.CancellationToken);
}
