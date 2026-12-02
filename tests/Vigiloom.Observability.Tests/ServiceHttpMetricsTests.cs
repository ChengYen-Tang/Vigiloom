using Google.Protobuf;
using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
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
public sealed class ServiceHttpMetricsTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task UsesCommonRangeWhenAnHttpSeriesStartsLater() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            var options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            var now = DateTimeOffset.UtcNow;
            var start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            var source = new ServiceSource("range-source", new byte[32], now);
            var service = new MonitoredService(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), start.AddDays(-1));
            await using (var db = new ServiceObservabilityDbContext(options))
            {
                db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            var factory = new PooledDbContextFactory<ServiceObservabilityDbContext>(options);
            var resource = new ResourceMetrics { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "orders" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node-a" } });
            var scope = new ScopeMetrics { Scope = new InstrumentationScope { Name = "Microsoft.AspNetCore.Hosting" } };
            var histogram = new Histogram { AggregationTemporality = AggregationTemporality.Cumulative };
            foreach (var (status, firstMinute) in new[] { (200, 1), (500, 2) })
            foreach (var minute in Enumerable.Range(firstMinute, 5 - firstMinute))
            {
                var count = (ulong)(minute - firstMinute + 1);
                histogram.DataPoints.Add(new HistogramDataPoint { StartTimeUnixNano = (ulong)start.ToUnixTimeMilliseconds() * 1_000_000,
                    TimeUnixNano = (ulong)start.AddMinutes(minute).ToUnixTimeMilliseconds() * 1_000_000, Count = count, Sum = count * 0.1,
                    BucketCounts = { count }, Attributes = { new KeyValue { Key = "http.response.status_code", Value = new AnyValue { IntValue = status } } } });
            }
            var metric = new Metric { Name = "http.server.request.duration", Unit = "s", Histogram = histogram };
            Assert.AreEqual(MetricIngestionStatus.Accepted, await new MetricIngestion(factory).WriteAsync(source.Id, resource, scope, metric, token));
            var result = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
            Assert.AreEqual("Available", result.State);
            Assert.AreEqual(4L, result.RequestCount);
            Assert.AreEqual(start.AddMinutes(2), result.ObservedFrom);
            Assert.AreEqual(start.AddMinutes(4), result.ObservedTo);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task DeltaCrossingRequestedEndIsNotCountedAsMissing() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            var options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            var now = DateTimeOffset.UtcNow;
            var start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            var source = new ServiceSource("range-source", new byte[32], now);
            var service = new MonitoredService(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), start.AddDays(-1));
            await using (var db = new ServiceObservabilityDbContext(options))
            {
                db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            var factory = new PooledDbContextFactory<ServiceObservabilityDbContext>(options);
            var resource = new ResourceMetrics { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "orders" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node-a" } });
            var scope = new ScopeMetrics { Scope = new InstrumentationScope { Name = "Microsoft.AspNetCore.Hosting" } };
            var histogram = new Histogram { AggregationTemporality = AggregationTemporality.Delta };
            histogram.DataPoints.Add(new HistogramDataPoint { StartTimeUnixNano = (ulong)start.ToUnixTimeMilliseconds() * 1_000_000,
                TimeUnixNano = (ulong)start.AddMinutes(5).ToUnixTimeMilliseconds() * 1_000_000, Count = 1, Sum = 0.1,
                BucketCounts = { 1 }, Attributes = { new KeyValue { Key = "http.response.status_code", Value = new AnyValue { IntValue = 200 } } } });
            var metric = new Metric { Name = "http.server.request.duration", Unit = "s", Histogram = histogram };
            Assert.AreEqual(MetricIngestionStatus.Accepted, await new MetricIngestion(factory).WriteAsync(source.Id, resource, scope, metric, token));
            Assert.AreEqual(MetricRollupStatus.Complete, await new MetricRollupMaterializer(factory).MaterializeAsync(service.Id, start, token));
            var result = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start.AddSeconds(90), start.AddSeconds(100), token);
            Assert.AreEqual("Incomplete", result.State);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task RangeCombinesRawAndPrunedCumulativeWindows() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            var options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            var now = DateTimeOffset.UtcNow;
            var start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-15);
            var source = new ServiceSource("range-source", new byte[32], now);
            var service = new MonitoredService(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), start.AddDays(-1));
            await using (var db = new ServiceObservabilityDbContext(options))
            {
                db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            var factory = new PooledDbContextFactory<ServiceObservabilityDbContext>(options);
            var resource = new ResourceMetrics { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "orders" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node-a" } });
            var scope = new ScopeMetrics { Scope = new InstrumentationScope { Name = "Microsoft.AspNetCore.Hosting", Version = "10" } };
            var histogram = new Histogram { AggregationTemporality = AggregationTemporality.Cumulative };
            var epoch = (ulong)start.AddMinutes(-1).ToUnixTimeMilliseconds() * 1_000_000;
            foreach (var (minute, count, sum) in new[] { (1, 4UL, 2d), (2, 7UL, 5d), (6, 12UL, 9d), (7, 15UL, 12d) })
                histogram.DataPoints.Add(new HistogramDataPoint { StartTimeUnixNano = epoch,
                    TimeUnixNano = (ulong)start.AddMinutes(minute).ToUnixTimeMilliseconds() * 1_000_000,
                    Count = count, Sum = sum, BucketCounts = { count }, Attributes = { new KeyValue { Key = "http.response.status_code", Value = new AnyValue { IntValue = 200 } } } });
            var metric = new Metric { Name = "http.server.request.duration", Unit = "s", Histogram = histogram };
            Assert.AreEqual(MetricIngestionStatus.Accepted, await new MetricIngestion(factory).WriteAsync(source.Id, resource, scope, metric, token));
            Assert.AreEqual(MetricRollupStatus.Complete, await new MetricRollupMaterializer(factory).MaterializeAsync(service.Id, start, token));
            await using (var db = new ServiceObservabilityDbContext(options))
            {
                await using var transaction = await db.Database.BeginTransactionAsync(token);
                await db.MetricPoints.Where(x => x.ServiceId == service.Id && x.OccurredAt < start.AddMinutes(5)).ExecuteDeleteAsync(token);
                var window = await db.MetricRollupWindows.SingleAsync(x => x.ServiceId == service.Id && x.WindowStart == start, token);
                window.RawPruned = true;
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
            }
            var result = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(10), token);
            Assert.AreEqual("Available", result.State);
            Assert.AreEqual(11L, result.RequestCount);
            Assert.AreEqual(10000d / 11, result.MeanDurationMilliseconds!.Value, 0.001);
            Assert.AreEqual(start.AddMinutes(1), result.ObservedFrom);
            Assert.AreEqual(start.AddMinutes(7), result.ObservedTo);
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task ReadsRealIngestedMetricsWithoutScheduledProjection(int scenario) =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            var options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            var now = DateTimeOffset.UtcNow;
            var start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            var source = new ServiceSource("http-source", new byte[32], now);
            var service = new MonitoredService(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), start.AddDays(-1));
            await using (var db = new ServiceObservabilityDbContext(options))
            {
                db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            var factory = new PooledDbContextFactory<ServiceObservabilityDbContext>(options);
            var resource = new ResourceMetrics { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "orders" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node-a" } });
            var scope = new ScopeMetrics { Scope = new InstrumentationScope { Name = "Microsoft.AspNetCore.Hosting", Version = "10" } };
            var first = (ulong)start.AddMinutes(1).ToUnixTimeMilliseconds() * 1_000_000;
            var last = (ulong)start.AddMinutes(2).ToUnixTimeMilliseconds() * 1_000_000;
            var epoch = (ulong)start.AddMinutes(-1).ToUnixTimeMilliseconds() * 1_000_000;
            var ingest = new MetricIngestion(factory);
            Metric? metric = null;
            foreach (var (code, count, seconds) in new[] { (200, 8UL, 1.6), (500, 2UL, 0.8) })
            {
                var histogram = new Histogram { AggregationTemporality = AggregationTemporality.Cumulative };
                var attribute = new KeyValue { Key = "http.response.status_code", Value = new AnyValue { IntValue = code } };
                var firstPoint = new HistogramDataPoint { StartTimeUnixNano = epoch, TimeUnixNano = first, Count = 3, Sum = 0.3, BucketCounts = { 3 }, Attributes = { attribute } };
                var lastPoint = new HistogramDataPoint { StartTimeUnixNano = epoch, TimeUnixNano = last, Count = 3 + count, Sum = 0.3 + seconds, BucketCounts = { 3 + count }, Attributes = { attribute } };
                if (code == 500)
                {
                    firstPoint.Attributes.Add(new KeyValue { Key = "error.type", Value = new AnyValue { StringValue = "500" } });
                    lastPoint.Attributes.Add(new KeyValue { Key = "error.type", Value = new AnyValue { StringValue = "500" } });
                    firstPoint.Attributes.Add(new KeyValue { Key = "aspnetcore.request.is_unhandled", Value = new AnyValue { BoolValue = true } });
                    lastPoint.Attributes.Add(new KeyValue { Key = "aspnetcore.request.is_unhandled", Value = new AnyValue { BoolValue = true } });
                }
                else
                {
                    firstPoint.Attributes.Add(new KeyValue { Key = "http.route", Value = new AnyValue { StringValue = "/orders" } });
                    lastPoint.Attributes.Add(new KeyValue { Key = "http.route", Value = new AnyValue { StringValue = "/orders" } });
                }
                histogram.DataPoints.Add(firstPoint); histogram.DataPoints.Add(lastPoint);
                metric = new Metric { Name = "http.server.request.duration", Unit = "s", Histogram = histogram };
                var exportResource = resource.Clone();
                if (code == 500)
                {
                    var reordered = exportResource.Resource.Attributes.Reverse().ToArray();
                    exportResource.Resource.Attributes.Clear(); exportResource.Resource.Attributes.Add(reordered);
                }
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, exportResource, scope, metric, token));
            }
            if (scenario == 0)
            {
                var other = new Metric { Name = "unrelated.metric", Gauge = new Gauge() };
                for (var i = 0; i < 1001; i++)
                    other.Gauge.DataPoints.Add(new NumberDataPoint { TimeUnixNano = first, AsInt = i });
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, resource, scope, other, token));
            }
            if (scenario == 2)
            {
                await using var legacy = new ServiceObservabilityDbContext(options);
                await legacy.MetricContexts.Where(x => x.ServiceId == service.Id && x.MetricName == "http.server.request.duration")
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.MetricName, (string?)null), token);
            }
            var result = await new ServiceHttpMetricsReader(factory).ReadAsync(service.Id, token);
            if (result.State != "Available")
            {
                await using var diagnostic = new ServiceObservabilityDbContext(options);
                MetricWindow.TryForSample((ulong)start.ToUnixTimeMilliseconds() * 1_000_000, out var metricWindow);
                var raw = await MetricWindowInputs.ReadAsync(diagnostic, service.Id, metricWindow, token);
                var grouped = MetricWindowGrouping.Group(source.Id, service.Id, metricWindow, raw.Points);
                var details = grouped.Series.Select(x => MetricRollupEncoding.Encode(x, metricWindow))
                    .Select(x => $"{x?.Mode}:{x?.QualityFlags}:{x?.ResultPayload?.Length}");
                Assert.Fail($"State={result.State}, raw={raw.Points.Count}, requiresRaw={grouped.RequiresRaw}, series={string.Join(',', details)}");
            }
            Assert.AreEqual("Available", result.State);
            Assert.AreEqual(10L, result.RequestCount);
            Assert.AreEqual(240d, result.MeanDurationMilliseconds!.Value, 0.001);
            Assert.AreEqual(0.2d, result.ErrorRatio!.Value, 0.001);
            var range = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
            Assert.AreEqual("Available", range.State);
            Assert.AreEqual(10L, range.RequestCount);
            Assert.AreEqual(240d, range.MeanDurationMilliseconds!.Value, 0.001);
            Assert.AreEqual(0.2d, range.ErrorRatio!.Value, 0.001);
            await using var verify = new ServiceObservabilityDbContext(options);
            Assert.AreEqual(0, await verify.MetricRollupSeries.CountAsync(token));
            if (scenario == 1)
            {
                Assert.AreEqual(MetricRollupStatus.Complete, await new MetricRollupMaterializer(factory).MaterializeAsync(service.Id, start, token));
                await using (var transaction = await verify.Database.BeginTransactionAsync(token))
                {
                    await verify.MetricPoints.Where(x => x.ServiceId == service.Id).ExecuteDeleteAsync(token);
                    var state = await verify.MetricRollupWindows.SingleAsync(x => x.ServiceId == service.Id, token);
                    state.RawPruned = true;
                    await verify.SaveChangesAsync(token);
                    await transaction.CommitAsync(token);
                }
                var projected = await new ServiceHttpMetricsReader(factory).ReadAsync(service.Id, token);
                Assert.AreEqual("Available", projected.State);
                Assert.AreEqual(10L, projected.RequestCount);
                Assert.AreEqual(240d, projected.MeanDurationMilliseconds!.Value, 0.001);
                var pruned = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
                Assert.AreEqual("Available", pruned.State);
                Assert.AreEqual(10L, pruned.RequestCount);
                verify.MetricRollupWindows.Add(new MetricRollupWindow { ServiceId = service.Id, WindowStart = start.AddMinutes(10),
                    InputRevision = 1, ProjectedRevision = 1, ProjectionVersion = MetricRollupMaterializer.ProjectionVersion,
                    ProjectedAt = now, IsComplete = true, RawPruned = true });
                await verify.SaveChangesAsync(token);
                var historical = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
                Assert.AreEqual("Available", historical.State);
                Assert.AreEqual(10L, historical.RequestCount);
            }
            else if (scenario == 0)
            {
                var duplicateProfile = resource.Clone();
                duplicateProfile.Resource.Attributes.Add(new KeyValue { Key = "example.pipeline", Value = new AnyValue { StringValue = "other" } });
                Assert.IsNotNull(metric);
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, duplicateProfile, scope, metric, token));
                var ambiguous = await new ServiceHttpMetricsReader(factory).ReadAsync(service.Id, token);
                Assert.AreEqual("AmbiguousSource", ambiguous.State);
                Assert.IsNull(ambiguous.RequestCount);
                var ambiguousRange = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
                Assert.AreEqual("AmbiguousSource", ambiguousRange.State);
            }
            else
            {
                Assert.IsNotNull(metric);
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, resource, scope, metric, token));
                var replay = await new ServiceHttpMetricsReader(factory).ReadAsync(service.Id, token);
                Assert.AreEqual("Incomplete", replay.State);
                Assert.IsNull(replay.RequestCount);
                var replayRange = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
                Assert.AreEqual("Incomplete", replayRange.State);
            }
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task SummarizesOnlyCompatibleReceivedHistograms(bool cumulative, bool staggered) =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            var options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            var now = DateTimeOffset.UtcNow;
            var start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            var source = new ServiceSource("http-source", new byte[32], now);
            var service = new MonitoredService(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), start.AddDays(-1));
            var instance = Guid.CreateVersion7();
            var otherInstance = Guid.CreateVersion7();
            var window = new MetricRollupWindow { ServiceId = service.Id, WindowStart = start, InputRevision = 1,
                ProjectedRevision = 1, ProjectionVersion = MetricRollupMaterializer.ProjectionVersion, ProjectedAt = now, IsComplete = true, RawPruned = true };
            await using (var db = new ServiceObservabilityDbContext(options))
            {
                db.Sources.Add(source); db.Services.Add(service); db.MetricRollupWindows.Add(window);
                await db.SaveChangesAsync(token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Instances] ([Id],[ServiceId],[SourceScopeId],[ExternalInstanceId],[CreatedAt],[UpdatedAt]) VALUES ({instance},{service.Id},{source.Id},{"node-a"},{now},{now})", token);
                if (staggered)
                    await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Instances] ([Id],[ServiceId],[SourceScopeId],[ExternalInstanceId],[CreatedAt],[UpdatedAt]) VALUES ({otherInstance},{service.Id},{source.Id},{"node-b"},{now},{now})", token);
                var inputs = new List<(int Status, ulong Population, double Seconds, Guid Instance, int Offset)>
                {
                    (200, 8, 1.6, instance, 0), (500, 2, 0.8, instance, 0)
                };
                if (staggered) inputs.Add((200, 5, 1.5, otherInstance, 23));
                foreach (var (status, population, seconds, currentInstance, offset) in inputs)
                {
                    var from = (ulong)start.AddSeconds(offset).ToUnixTimeMilliseconds() * 1_000_000;
                    var to = (ulong)start.AddSeconds((staggered ? 270 : 300) + offset).ToUnixTimeMilliseconds() * 1_000_000;
                    var attributes = new KeyValue { Key = "http.response.status_code", Value = new AnyValue { IntValue = status } };
                    var histogram = new Histogram { AggregationTemporality = cumulative ? AggregationTemporality.Cumulative : AggregationTemporality.Delta };
                    if (cumulative) histogram.DataPoints.Add(new HistogramDataPoint { StartTimeUnixNano = from - 1, TimeUnixNano = from, Count = 3, Sum = 0.3, Attributes = { attributes } });
                    histogram.DataPoints.Add(new HistogramDataPoint { StartTimeUnixNano = cumulative ? from - 1 : from, TimeUnixNano = to,
                        Count = population + (cumulative ? 3UL : 0UL), Sum = seconds + (cumulative ? 0.3 : 0), Attributes = { attributes } });
                    var payload = new ResourceMetrics { Resource = new Resource(), ScopeMetrics = { new ScopeMetrics { Scope = new InstrumentationScope { Name = "Microsoft.AspNetCore.Hosting", Version = "10" },
                        Metrics = { new Metric { Name = "http.server.request.duration", Unit = "s", Histogram = histogram } } } } }.ToByteArray();
                    var originalLength = payload.Length;
                    if (status == 500)
                    {
                        using var output = new MemoryStream();
                        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(payload);
                        payload = output.ToArray();
                    }
                    var hash = new byte[32]; BitConverter.GetBytes(status + offset).CopyTo(hash, 0);
                    db.MetricRollupSeries.Add(new MetricRollupSeries { WindowRowId = window.RowId, ServiceId = service.Id, InstanceId = currentInstance,
                        IdentityHash = hash, IdentityBytes = [1], Mode = cumulative ? MetricRollupMode.CumulativeHistogramSnapshots : MetricRollupMode.DeltaHistogram,
                        InputCount = cumulative ? 2 : 1, ResultVersion = status == 500 ? 2 : 1, ResultPayload = payload,
                        UncompressedPayloadBytes = status == 500 ? originalLength : null });
                }
                if (staggered)
                {
                    for (var i = 0; i < 201; i++)
                    {
                        var payload = new ResourceMetrics { ScopeMetrics = { new ScopeMetrics
                        {
                            Metrics = { new Metric { Name = $"unrelated.metric.{i}", Gauge = new Gauge() } }
                        } } }.ToByteArray();
                        var hash = new byte[32];
                        BitConverter.GetBytes(10_000 + i).CopyTo(hash, 0);
                        db.MetricRollupSeries.Add(new MetricRollupSeries { WindowRowId = window.RowId, ServiceId = service.Id,
                            IdentityHash = hash, IdentityBytes = [1], Mode = MetricRollupMode.GaugeSnapshot,
                            InputCount = 1, ResultVersion = 1, ResultPayload = payload });
                    }
                }
                await db.SaveChangesAsync(token);
            }
            var reader = new ServiceHttpMetricsReader(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            var result = await reader.ReadAsync(service.Id, token);
            Assert.AreEqual("Available", result.State);
            Assert.AreEqual(staggered ? 15L : 10L, result.RequestCount);
            Assert.AreEqual(staggered ? 260d : 240d, result.MeanDurationMilliseconds!.Value, 0.001);
            Assert.AreEqual(staggered ? 2d / 15d : 0.2d, result.ErrorRatio!.Value, 0.001);
            Assert.AreEqual(start, result.ObservedFrom);
            Assert.AreEqual(staggered ? start.AddSeconds(293) : start.AddMinutes(5), result.ObservedTo);

            if (staggered)
            {
                await using var mismatch = new ServiceObservabilityDbContext(options);
                var row = await mismatch.MetricRollupSeries.SingleAsync(x => x.InstanceId == instance && x.ResultVersion == 1, token);
                var original = row.ResultPayload!;
                var changed = ResourceMetrics.Parser.ParseFrom(original);
                changed.ScopeMetrics[0].Metrics[0].Histogram.DataPoints[0].TimeUnixNano += 1_000_000_000;
                row.ResultPayload = changed.ToByteArray(); await mismatch.SaveChangesAsync(token);
                Assert.AreEqual("Incomplete", (await reader.ReadAsync(service.Id, token)).State);
                row.ResultPayload = original; await mismatch.SaveChangesAsync(token);
            }

            var rangeReader = new HttpMetricRangeReader(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            if (!staggered)
            {
                var range = await rangeReader.ReadAsync(service.Id, start, start.AddMinutes(5), token);
                Assert.AreEqual("Available", range.State);
                Assert.AreEqual(10L, range.RequestCount);
                Assert.AreEqual(240d, range.MeanDurationMilliseconds!.Value, 0.001);
                if (!cumulative)
                {
                    var partial = await rangeReader.ReadAsync(service.Id, start.AddMinutes(1), start.AddMinutes(2), token);
                    Assert.AreEqual("Incomplete", partial.State);
                }
            }

            await using (var db = new ServiceObservabilityDbContext(options))
            {
                var compressed = await db.MetricRollupSeries.SingleAsync(x => x.ResultVersion == 2, token);
                var actualLength = compressed.UncompressedPayloadBytes;
                compressed.UncompressedPayloadBytes = 4 * 1024 * 1024 + 1;
                await db.SaveChangesAsync(token);
                Assert.AreEqual("Incomplete", (await reader.ReadAsync(service.Id, token)).State);
                compressed.UncompressedPayloadBytes = actualLength;
                await db.SaveChangesAsync(token);
            }

            await using (var db = new ServiceObservabilityDbContext(options))
            {
                var series = await db.MetricRollupSeries.SingleAsync(x => x.ResultVersion == 2, token);
                series.QualityFlags = (long)MetricRollupQuality.Overlap;
                await db.SaveChangesAsync(token);
            }
            var invalid = await reader.ReadAsync(service.Id, token);
            Assert.AreEqual("Incomplete", invalid.State);
            Assert.IsNull(invalid.MeanDurationMilliseconds);
            Assert.IsNull(invalid.ErrorRatio);
            var invalidRange = await rangeReader.ReadAsync(service.Id, start, start.AddMinutes(5), token);
            Assert.AreEqual("Incomplete", invalidRange.State);
        }, context.CancellationToken);
}
