using Vigiloom.Contracts.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class CollectorCounterTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Counters_RespectMappingsInstancesDimensionsAndLateSamples() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync( async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource monitor = new("monitor", new byte[32], now);
            ServiceSource business = new("business", new byte[32], now);
            ServiceSource another = new("another", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(monitor.Id, "collector", "prod", "Collector", now), now.AddHours(-1));
            CollectorRegistration collector = new("collector", service.Id, now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Sources.AddRange(monitor, business, another); db.Services.Add(service); db.Collectors.Add(collector);
                db.CollectorRoutes.Add(new CollectorRoute(collector.Id, business.Id, "otlp_http/a"));
                await db.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            MetricIngestion ingest = new(factory);
            async Task Write(string instance, string exporter, string dimension, long value, DateTimeOffset measured,
                AggregationTemporality temporality = AggregationTemporality.Cumulative, string? host = null, uint flags = 0,
                string metricName = "otelcol_exporter_sent_log_records")
            {
                ResourceMetrics resource = new() { Resource = new Resource() };
                resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "collector" } });
                resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
                resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = instance } });
                if (host is not null) resource.Resource.Attributes.Add(new KeyValue { Key = "host.name", Value = new AnyValue { StringValue = host } });
                NumberDataPoint point = new()
                { TimeUnixNano = (ulong)measured.ToUnixTimeMilliseconds() * 1_000_000,
                    StartTimeUnixNano = (ulong)now.AddSeconds(-55).ToUnixTimeMilliseconds() * 1_000_000, AsInt = value, Flags = flags };
                point.Attributes.Add(new KeyValue { Key = "exporter", Value = new AnyValue { StringValue = exporter } });
                point.Attributes.Add(new KeyValue { Key = "server.address", Value = new AnyValue { StringValue = dimension } });
                Metric metric = new() { Name = metricName, Sum = new Sum { IsMonotonic = true, AggregationTemporality = temporality, DataPoints = { point } } };
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(monitor.Id, resource, new ScopeMetrics(), metric, token));
            }
            await Write("a", "otlp_http/a", "first", 10, now);
            await Write("a", "otlp_http/a", "first", 2, now.AddSeconds(-10)); // arrives later
            await Write("a", "otlp_http/a", "second", 20, now);
            await Write("a", "otlp_http/b", "other", 30, now);
            await Write("b", "otlp_http/a", "first", 40, now);
            await Write("a", "otlp_http/a", "first", 3, now.AddSeconds(-50), metricName: "otelcol_exporter_send_failed_log_records");
            await Write("a", "otlp_http/a", "first", 4, now.AddSeconds(-30), metricName: "otelcol_exporter_send_failed_log_records");
            await Write("a", "otlp_http/a", "first", 6, now.AddSeconds(-10), metricName: "otelcol_exporter_send_failed_log_records");
            Guid instanceA, instanceB;
            await using (ServiceObservabilityDbContext db = new(options))
            {
                instanceA = await db.Instances.Where(x => x.ServiceId == service.Id && x.ExternalInstanceId == "a").Select(x => x.Id).SingleAsync(token);
                instanceB = await db.Instances.Where(x => x.ServiceId == service.Id && x.ExternalInstanceId == "b").Select(x => x.Id).SingleAsync(token);
            }
            CollectorCounters query = new(factory);
            CollectorCounterPage? a = await query.QueryAsync(collector.Id, business.Id, instanceA, token);
            Assert.IsNotNull(a);
            Assert.IsFalse(a.Incomplete);
            Assert.HasCount(3, a.Counters);
            Assert.AreSequenceEqual(new[] { "10", "20", "6" }, a.Counters.Select(x => x.Value).ToArray(), SequenceOrder.InAnyOrder);
            Assert.AreEqual(FailureObservation.Increased, a.Failures.Single(x => x.Metric == "otelcol_exporter_send_failed_log_records").Observation);
            Assert.AreEqual(FailureObservation.Unknown, a.Failures.Single(x => x.Metric == "otelcol_exporter_send_failed_spans").Observation);
            long futureId;
            DateTimeOffset originalReceipt;
            await using (ServiceObservabilityDbContext db = new(options))
            {
                byte[] failureName = System.Text.Encoding.Unicode.GetBytes("otelcol_exporter_send_failed_log_records");
                string clockSql = db.MetricPoints.Where(x => x.ReceivedAt > DateTimeOffset.UtcNow).ToQueryString();
                Assert.Contains("SYSUTCDATETIME", clockSql, StringComparison.OrdinalIgnoreCase);
                Domain.Telemetry.MetricPoint? latestFailure = await db.MetricPoints.Where(x => x.ServiceId == service.Id && x.Context.MetricNameBytes == failureName)
                    .OrderByDescending(x => x.OccurredAt).FirstAsync(token);
                futureId = latestFailure.RowId; originalReceipt = latestFailure.ReceivedAt;
                latestFailure.ReceivedAt = DateTimeOffset.UtcNow.AddHours(1);
                await db.SaveChangesAsync(token);
            }
            CollectorCounterPage? future = await query.QueryAsync(collector.Id, business.Id, instanceA, token);
            Assert.IsNotNull(future);
            Assert.AreEqual(FailureObservation.Unknown, future.Failures.Single(x => x.Metric == "otelcol_exporter_send_failed_log_records").Observation);
            await using (ServiceObservabilityDbContext db = new(options))
                await db.MetricPoints.Where(x => x.RowId == futureId).ExecuteUpdateAsync(x => x.SetProperty(p => p.ReceivedAt, originalReceipt), token);
            await using (ServiceObservabilityDbContext db = new(options))
                await db.Database.ExecuteSqlAsync($"UPDATE [service].[Sources] SET [RevokedAt] = {now} WHERE [Id] = {business.Id}", token);
            CollectorCounterPage? revoked = await query.QueryAsync(collector.Id, business.Id, instanceA, token);
            Assert.IsNotNull(revoked);
            Assert.IsNotNull(revoked.TargetSourceRevokedAt);
            Assert.AreEqual(FailureObservation.Unknown, revoked.Failures.Single(x => x.Metric == "otelcol_exporter_send_failed_log_records").Observation);
            await using (ServiceObservabilityDbContext db = new(options))
                await db.Database.ExecuteSqlAsync($"UPDATE [service].[Sources] SET [RevokedAt] = NULL WHERE [Id] = {business.Id}", token);
            Assert.AreNotEqual(a.Counters[0].Series, a.Counters[1].Series);
            Assert.DoesNotContain(x => x.Series.Contains("first", StringComparison.Ordinal), a.Counters);
            await Write("a", "otlp_http/a", "first", 50, now, host: "other-host");
            CollectorCounterPage? differentResource = await query.QueryAsync(collector.Id, business.Id, instanceA, token);
            Assert.IsNotNull(differentResource);
            Assert.HasCount(4, differentResource.Counters);
            await Write("a", "otlp_http/a", "first", 0, now.AddMilliseconds(1), flags: (uint)DataPointFlags.NoRecordedValueMask);
            CollectorCounterPage? missingValue = await query.QueryAsync(collector.Id, business.Id, instanceA, token);
            Assert.IsNotNull(missingValue);
            Assert.IsTrue(missingValue.Incomplete);
            Assert.AreSequenceEqual(new[] { "20", "50", "6" }, missingValue.Counters.Select(x => x.Value).ToArray(), SequenceOrder.InAnyOrder);
            Assert.AreEqual(FailureObservation.Increased, missingValue.Failures.Single(x => x.Metric == "otelcol_exporter_send_failed_log_records").Observation);
            CollectorCounterPage? b = await query.QueryAsync(collector.Id, business.Id, instanceB, token);
            Assert.IsNotNull(b);
            Assert.AreEqual("40", b.Counters.Single().Value);
            Assert.IsNull(await query.QueryAsync(collector.Id, another.Id, instanceA, token));
            await Write("a", "otlp_http/a", "invalid", 1, now, AggregationTemporality.Delta);
            CollectorCounterPage? unsupported = await query.QueryAsync(collector.Id, business.Id, instanceA, token);
            Assert.IsNotNull(unsupported);
            Assert.IsTrue(unsupported.Incomplete);
            Assert.HasCount(3, unsupported.Counters);
            await Write("a", "otlp_http/b", "second", 77, now.AddMilliseconds(2), AggregationTemporality.Delta);
            CollectorCounterPage? otherExporter = await query.QueryAsync(collector.Id, business.Id, instanceA, token);
            Assert.IsNotNull(otherExporter);
            Assert.AreSequenceEqual(new[] { "20", "50", "6" }, otherExporter.Counters.Select(x => x.Value).ToArray(), SequenceOrder.InAnyOrder);
            await Write("a", "otlp_http/a", "first", 3, now.AddMilliseconds(3), AggregationTemporality.Delta, host: "other-host");
            CollectorCounterPage? latestUnsupported = await query.QueryAsync(collector.Id, business.Id, instanceA, token);
            Assert.IsNotNull(latestUnsupported);
            Assert.IsTrue(latestUnsupported.Incomplete);
            Assert.AreSequenceEqual(new[] { "20", "6" }, latestUnsupported.Counters.Select(x => x.Value).ToArray(), SequenceOrder.InAnyOrder);
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "collector" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "a" } });
            Metric historicalFailures = new() { Name = "otelcol_exporter_send_failed_log_records", Sum = new Sum { IsMonotonic = true, AggregationTemporality = AggregationTemporality.Cumulative } };
            for (int i = 0; i < 130; i++)
            {
                NumberDataPoint old = new()
                { StartTimeUnixNano = (ulong)now.AddMinutes(-30).ToUnixTimeMilliseconds() * 1_000_000,
                    TimeUnixNano = (ulong)now.AddMinutes(-10).ToUnixTimeMilliseconds() * 1_000_000, AsInt = i };
                old.Attributes.Add(new KeyValue { Key = "exporter", Value = new AnyValue { StringValue = "otlp_http/a" } });
                old.Attributes.Add(new KeyValue { Key = "server.address", Value = new AnyValue { StringValue = "first" } });
                historicalFailures.Sum.DataPoints.Add(old);
            }
            Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(monitor.Id, resource, new ScopeMetrics(), historicalFailures, token));
            CollectorCounterPage? historical = await query.QueryAsync(collector.Id, business.Id, instanceA, token);
            Assert.IsNotNull(historical);
            Assert.IsTrue(historical.Incomplete);
            Assert.AreEqual(FailureObservation.Increased, historical.Failures.Single(x => x.Metric == "otelcol_exporter_send_failed_log_records").Observation);
            Metric large = new() { Name = "otelcol_exporter_sent_log_records", Sum = new Sum { IsMonotonic = true, AggregationTemporality = AggregationTemporality.Cumulative } };
            for (int i = 0; i < 6; i++)
            {
                NumberDataPoint point = new() { TimeUnixNano = (ulong)now.AddSeconds(2).ToUnixTimeMilliseconds() * 1_000_000, AsInt = i };
                point.Attributes.Add(new KeyValue { Key = "exporter", Value = new AnyValue { StringValue = "otlp_http/a" } });
                point.Attributes.Add(new KeyValue { Key = "large.dimension", Value = new AnyValue { StringValue = new string((char)('a' + i), 200_000) } });
                large.Sum.DataPoints.Add(point);
            }
            Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(monitor.Id, resource, new ScopeMetrics(), large, token));
            CollectorCounterPage? bytesLimited = await query.QueryAsync(collector.Id, business.Id, instanceA, token);
            Assert.IsNotNull(bytesLimited);
            Assert.IsTrue(bytesLimited.Incomplete);
            Assert.IsLessThan(6, bytesLimited.Counters.Count(x => x.Value is "0" or "1" or "2" or "3" or "4" or "5"));
            Metric burst = new() { Name = "otelcol_exporter_sent_log_records", Sum = new Sum { IsMonotonic = true, AggregationTemporality = AggregationTemporality.Cumulative } };
            for (int i = 0; i < 130; i++)
            {
                NumberDataPoint point = new() { TimeUnixNano = (ulong)now.AddSeconds(3).ToUnixTimeMilliseconds() * 1_000_000, AsInt = i };
                point.Attributes.Add(new KeyValue { Key = "exporter", Value = new AnyValue { StringValue = "otlp_http/a" } });
                point.Attributes.Add(new KeyValue { Key = "test.dimension", Value = new AnyValue { IntValue = i } });
                burst.Sum.DataPoints.Add(point);
            }
            Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(monitor.Id, resource, new ScopeMetrics(), burst, token));
            CollectorCounterPage? truncated = await query.QueryAsync(collector.Id, business.Id, instanceA, token);
            Assert.IsNotNull(truncated);
            Assert.IsTrue(truncated.Incomplete);
            Assert.HasCount(128, truncated.Counters);
            Assert.AreEqual(FailureObservation.Increased, truncated.Failures.Single(x => x.Metric == "otelcol_exporter_send_failed_log_records").Observation);
        }, context.CancellationToken);
}
