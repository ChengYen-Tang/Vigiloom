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
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            ServiceSource source = new("range-source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), start.AddDays(-1));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "orders" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node-a" } });
            ScopeMetrics scope = new() { Scope = new InstrumentationScope { Name = "Microsoft.AspNetCore.Hosting" } };
            Histogram histogram = new() { AggregationTemporality = AggregationTemporality.Cumulative };
            foreach ((int status, int firstMinute) in new[] { (200, 1), (500, 2) })
            foreach (int minute in Enumerable.Range(firstMinute, 5 - firstMinute))
            {
                ulong count = (ulong)(minute - firstMinute + 1);
                histogram.DataPoints.Add(new HistogramDataPoint { StartTimeUnixNano = (ulong)start.ToUnixTimeMilliseconds() * 1_000_000,
                    TimeUnixNano = (ulong)start.AddMinutes(minute).ToUnixTimeMilliseconds() * 1_000_000, Count = count, Sum = count * 0.1,
                    BucketCounts = { count }, Attributes = { new KeyValue { Key = "http.response.status_code", Value = new AnyValue { IntValue = status } } } });
            }
            Metric metric = new() { Name = "http.server.request.duration", Unit = "s", Histogram = histogram };
            Assert.AreEqual(MetricIngestionStatus.Accepted, await new MetricIngestion(factory).WriteAsync(source.Id, resource, scope, metric, token));
            Contracts.Services.ServiceHttpMetrics result = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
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
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            ServiceSource source = new("range-source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), start.AddDays(-1));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "orders" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node-a" } });
            ScopeMetrics scope = new() { Scope = new InstrumentationScope { Name = "Microsoft.AspNetCore.Hosting" } };
            Histogram histogram = new() { AggregationTemporality = AggregationTemporality.Delta };
            histogram.DataPoints.Add(new HistogramDataPoint { StartTimeUnixNano = (ulong)start.ToUnixTimeMilliseconds() * 1_000_000,
                TimeUnixNano = (ulong)start.AddMinutes(5).ToUnixTimeMilliseconds() * 1_000_000, Count = 1, Sum = 0.1,
                BucketCounts = { 1 }, Attributes = { new KeyValue { Key = "http.response.status_code", Value = new AnyValue { IntValue = 200 } } } });
            Metric metric = new() { Name = "http.server.request.duration", Unit = "s", Histogram = histogram };
            Assert.AreEqual(MetricIngestionStatus.Accepted, await new MetricIngestion(factory).WriteAsync(source.Id, resource, scope, metric, token));
            Assert.AreEqual(MetricRollupStatus.Complete, await new MetricRollupMaterializer(factory).MaterializeAsync(service.Id, start, token));
            Contracts.Services.ServiceHttpMetrics result = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start.AddSeconds(90), start.AddSeconds(100), token);
            Assert.AreEqual("Incomplete", result.State);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task RangeCombinesRawAndPrunedCumulativeWindows() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-15);
            ServiceSource source = new("range-source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), start.AddDays(-1));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "orders" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node-a" } });
            ScopeMetrics scope = new() { Scope = new InstrumentationScope { Name = "Microsoft.AspNetCore.Hosting", Version = "10" } };
            Histogram histogram = new() { AggregationTemporality = AggregationTemporality.Cumulative };
            ulong epoch = (ulong)start.AddMinutes(-1).ToUnixTimeMilliseconds() * 1_000_000;
            foreach ((int minute, ulong count, double sum) in new[] { (1, 4UL, 2d), (2, 7UL, 5d), (6, 12UL, 9d), (7, 15UL, 12d) })
                histogram.DataPoints.Add(new HistogramDataPoint { StartTimeUnixNano = epoch,
                    TimeUnixNano = (ulong)start.AddMinutes(minute).ToUnixTimeMilliseconds() * 1_000_000,
                    Count = count, Sum = sum, BucketCounts = { count }, Attributes = { new KeyValue { Key = "http.response.status_code", Value = new AnyValue { IntValue = 200 } } } });
            Metric metric = new() { Name = "http.server.request.duration", Unit = "s", Histogram = histogram };
            Assert.AreEqual(MetricIngestionStatus.Accepted, await new MetricIngestion(factory).WriteAsync(source.Id, resource, scope, metric, token));
            Assert.AreEqual(MetricRollupStatus.Complete, await new MetricRollupMaterializer(factory).MaterializeAsync(service.Id, start, token));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                await db.MetricPoints.Where(x => x.ServiceId == service.Id && x.OccurredAt < start.AddMinutes(5)).ExecuteDeleteAsync(token);
                MetricRollupWindow? window = await db.MetricRollupWindows.SingleAsync(x => x.ServiceId == service.Id && x.WindowStart == start, token);
                window.RawPruned = true;
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
            }
            Contracts.Services.ServiceHttpMetrics? result = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(10), token);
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
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            ServiceSource source = new("http-source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), start.AddDays(-1));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source); db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "orders" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node-a" } });
            ScopeMetrics scope = new() { Scope = new InstrumentationScope { Name = "Microsoft.AspNetCore.Hosting", Version = "10" } };
            ulong first = (ulong)start.AddMinutes(1).ToUnixTimeMilliseconds() * 1_000_000;
            ulong last = (ulong)start.AddMinutes(2).ToUnixTimeMilliseconds() * 1_000_000;
            ulong epoch = (ulong)start.AddMinutes(-1).ToUnixTimeMilliseconds() * 1_000_000;
            MetricIngestion ingest = new(factory);
            Metric? metric = null;
            foreach ((int code, ulong count, double seconds) in new[] { (200, 8UL, 1.6), (500, 2UL, 0.8) })
            {
                Histogram histogram = new() { AggregationTemporality = AggregationTemporality.Cumulative };
                KeyValue attribute = new() { Key = "http.response.status_code", Value = new AnyValue { IntValue = code } };
                HistogramDataPoint firstPoint = new() { StartTimeUnixNano = epoch, TimeUnixNano = first, Count = 3, Sum = 0.3, BucketCounts = { 3 }, Attributes = { attribute } };
                HistogramDataPoint lastPoint = new() { StartTimeUnixNano = epoch, TimeUnixNano = last, Count = 3 + count, Sum = 0.3 + seconds, BucketCounts = { 3 + count }, Attributes = { attribute } };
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
                ResourceMetrics exportResource = resource.Clone();
                if (code == 500)
                {
                    KeyValue[] reordered = exportResource.Resource.Attributes.Reverse().ToArray();
                    exportResource.Resource.Attributes.Clear(); exportResource.Resource.Attributes.Add(reordered);
                }
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, exportResource, scope, metric, token));
            }
            if (scenario == 0)
            {
                Metric other = new() { Name = "unrelated.metric", Gauge = new Gauge() };
                for (int i = 0; i < 1001; i++)
                    other.Gauge.DataPoints.Add(new NumberDataPoint { TimeUnixNano = first, AsInt = i });
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, resource, scope, other, token));
            }
            if (scenario == 2)
            {
                await using ServiceObservabilityDbContext legacy = new(options);
                await legacy.MetricContexts.Where(x => x.ServiceId == service.Id && x.MetricName == "http.server.request.duration")
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.MetricName, (string?)null), token);
            }
            Contracts.Services.ServiceHttpMetrics? result = await new ServiceHttpMetricsReader(factory).ReadAsync(service.Id, token);
            if (result.State != "Available")
            {
                await using ServiceObservabilityDbContext diagnostic = new(options);
                MetricWindow.TryForSample((ulong)start.ToUnixTimeMilliseconds() * 1_000_000, out MetricWindow metricWindow);
                MetricWindowInputs.Result raw = await MetricWindowInputs.ReadAsync(diagnostic, service.Id, metricWindow, token);
                MetricWindowGrouping.Result grouped = MetricWindowGrouping.Group(source.Id, service.Id, metricWindow, raw.Points);
                IEnumerable<string> details = grouped.Series.Select(x => MetricRollupEncoding.Encode(x, metricWindow))
                    .Select(x => $"{x?.Mode}:{x?.QualityFlags}:{x?.ResultPayload?.Length}");
                Assert.Fail($"State={result.State}, raw={raw.Points.Count}, requiresRaw={grouped.RequiresRaw}, series={string.Join(',', details)}");
            }
            Assert.AreEqual("Available", result.State);
            Assert.AreEqual(10L, result.RequestCount);
            Assert.AreEqual(240d, result.MeanDurationMilliseconds!.Value, 0.001);
            Assert.AreEqual(0.2d, result.ErrorRatio!.Value, 0.001);
            Contracts.Services.ServiceHttpMetrics? range = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
            Assert.AreEqual("Available", range.State);
            Assert.AreEqual(10L, range.RequestCount);
            Assert.AreEqual(240d, range.MeanDurationMilliseconds!.Value, 0.001);
            Assert.AreEqual(0.2d, range.ErrorRatio!.Value, 0.001);
            await using ServiceObservabilityDbContext verify = new(options);
            Assert.AreEqual(0, await verify.MetricRollupSeries.CountAsync(token));
            if (scenario == 1)
            {
                Assert.AreEqual(MetricRollupStatus.Complete, await new MetricRollupMaterializer(factory).MaterializeAsync(service.Id, start, token));
                await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await verify.Database.BeginTransactionAsync(token))
                {
                    await verify.MetricPoints.Where(x => x.ServiceId == service.Id).ExecuteDeleteAsync(token);
                    MetricRollupWindow? state = await verify.MetricRollupWindows.SingleAsync(x => x.ServiceId == service.Id, token);
                    state.RawPruned = true;
                    await verify.SaveChangesAsync(token);
                    await transaction.CommitAsync(token);
                }
                Contracts.Services.ServiceHttpMetrics? projected = await new ServiceHttpMetricsReader(factory).ReadAsync(service.Id, token);
                Assert.AreEqual("Available", projected.State);
                Assert.AreEqual(10L, projected.RequestCount);
                Assert.AreEqual(240d, projected.MeanDurationMilliseconds!.Value, 0.001);
                Contracts.Services.ServiceHttpMetrics pruned = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
                Assert.AreEqual("Available", pruned.State);
                Assert.AreEqual(10L, pruned.RequestCount);
                verify.MetricRollupWindows.Add(new MetricRollupWindow { ServiceId = service.Id, WindowStart = start.AddMinutes(10),
                    InputRevision = 1, ProjectedRevision = 1, ProjectionVersion = MetricRollupMaterializer.ProjectionVersion,
                    ProjectedAt = now, IsComplete = true, RawPruned = true });
                await verify.SaveChangesAsync(token);
                Contracts.Services.ServiceHttpMetrics historical = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
                Assert.AreEqual("Available", historical.State);
                Assert.AreEqual(10L, historical.RequestCount);
            }
            else if (scenario == 0)
            {
                ResourceMetrics duplicateProfile = resource.Clone();
                duplicateProfile.Resource.Attributes.Add(new KeyValue { Key = "example.pipeline", Value = new AnyValue { StringValue = "other" } });
                Assert.IsNotNull(metric);
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, duplicateProfile, scope, metric, token));
                Contracts.Services.ServiceHttpMetrics ambiguous = await new ServiceHttpMetricsReader(factory).ReadAsync(service.Id, token);
                Assert.AreEqual("AmbiguousSource", ambiguous.State);
                Assert.IsNull(ambiguous.RequestCount);
                Contracts.Services.ServiceHttpMetrics ambiguousRange = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
                Assert.AreEqual("AmbiguousSource", ambiguousRange.State);
            }
            else
            {
                Assert.IsNotNull(metric);
                Assert.AreEqual(MetricIngestionStatus.Accepted, await ingest.WriteAsync(source.Id, resource, scope, metric, token));
                Contracts.Services.ServiceHttpMetrics replay = await new ServiceHttpMetricsReader(factory).ReadAsync(service.Id, token);
                Assert.AreEqual("Incomplete", replay.State);
                Assert.IsNull(replay.RequestCount);
                Contracts.Services.ServiceHttpMetrics replayRange = await new HttpMetricRangeReader(factory).ReadAsync(service.Id, start, start.AddMinutes(5), token);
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
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = DateTimeOffset.FromUnixTimeSeconds(now.ToUnixTimeSeconds() / 300 * 300).AddMinutes(-10);
            ServiceSource source = new("http-source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), start.AddDays(-1));
            Guid instance = Guid.CreateVersion7();
            Guid otherInstance = Guid.CreateVersion7();
            MetricRollupWindow window = new()
            { ServiceId = service.Id, WindowStart = start, InputRevision = 1,
                ProjectedRevision = 1, ProjectionVersion = MetricRollupMaterializer.ProjectionVersion, ProjectedAt = now, IsComplete = true, RawPruned = true };
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.Add(source); db.Services.Add(service); db.MetricRollupWindows.Add(window);
                await db.SaveChangesAsync(token);
                await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Instances] ([Id],[ServiceId],[SourceScopeId],[ExternalInstanceId],[CreatedAt],[UpdatedAt]) VALUES ({instance},{service.Id},{source.Id},{"node-a"},{now},{now})", token);
                if (staggered)
                    await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO [service].[Instances] ([Id],[ServiceId],[SourceScopeId],[ExternalInstanceId],[CreatedAt],[UpdatedAt]) VALUES ({otherInstance},{service.Id},{source.Id},{"node-b"},{now},{now})", token);
                List<(int Status, ulong Population, double Seconds, Guid Instance, int Offset)> inputs = new()
                {
                    (200, 8, 1.6, instance, 0), (500, 2, 0.8, instance, 0)
                };
                if (staggered) inputs.Add((200, 5, 1.5, otherInstance, 23));
                foreach ((int status, ulong population, double seconds, Guid currentInstance, int offset) in inputs)
                {
                    ulong from = (ulong)start.AddSeconds(offset).ToUnixTimeMilliseconds() * 1_000_000;
                    ulong to = (ulong)start.AddSeconds((staggered ? 270 : 300) + offset).ToUnixTimeMilliseconds() * 1_000_000;
                    KeyValue attributes = new() { Key = "http.response.status_code", Value = new AnyValue { IntValue = status } };
                    Histogram histogram = new() { AggregationTemporality = cumulative ? AggregationTemporality.Cumulative : AggregationTemporality.Delta };
                    if (cumulative) histogram.DataPoints.Add(new HistogramDataPoint { StartTimeUnixNano = from - 1, TimeUnixNano = from, Count = 3, Sum = 0.3, Attributes = { attributes } });
                    histogram.DataPoints.Add(new HistogramDataPoint { StartTimeUnixNano = cumulative ? from - 1 : from, TimeUnixNano = to,
                        Count = population + (cumulative ? 3UL : 0UL), Sum = seconds + (cumulative ? 0.3 : 0), Attributes = { attributes } });
                    byte[]? payload = new ResourceMetrics { Resource = new Resource(), ScopeMetrics = { new ScopeMetrics { Scope = new InstrumentationScope { Name = "Microsoft.AspNetCore.Hosting", Version = "10" },
                        Metrics = { new Metric { Name = "http.server.request.duration", Unit = "s", Histogram = histogram } } } } }.ToByteArray();
                    int originalLength = payload.Length;
                    if (status == 500)
                    {
                        using MemoryStream output = new();
                        using (GZipStream gzip = new(output, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(payload);
                        payload = output.ToArray();
                    }
                    byte[] hash = new byte[32]; BitConverter.GetBytes(status + offset).CopyTo(hash, 0);
                    db.MetricRollupSeries.Add(new MetricRollupSeries { WindowRowId = window.RowId, ServiceId = service.Id, InstanceId = currentInstance,
                        IdentityHash = hash, IdentityBytes = [1], Mode = cumulative ? MetricRollupMode.CumulativeHistogramSnapshots : MetricRollupMode.DeltaHistogram,
                        InputCount = cumulative ? 2 : 1, ResultVersion = status == 500 ? 2 : 1, ResultPayload = payload,
                        UncompressedPayloadBytes = status == 500 ? originalLength : null });
                }
                if (staggered)
                {
                    for (int i = 0; i < 201; i++)
                    {
                        byte[] payload = new ResourceMetrics { ScopeMetrics = { new ScopeMetrics
                        {
                            Metrics = { new Metric { Name = $"unrelated.metric.{i}", Gauge = new Gauge() } }
                        } } }.ToByteArray();
                        byte[] hash = new byte[32];
                        BitConverter.GetBytes(10_000 + i).CopyTo(hash, 0);
                        db.MetricRollupSeries.Add(new MetricRollupSeries { WindowRowId = window.RowId, ServiceId = service.Id,
                            IdentityHash = hash, IdentityBytes = [1], Mode = MetricRollupMode.GaugeSnapshot,
                            InputCount = 1, ResultVersion = 1, ResultPayload = payload });
                    }
                }
                await db.SaveChangesAsync(token);
            }
            ServiceHttpMetricsReader reader = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            Contracts.Services.ServiceHttpMetrics? result = await reader.ReadAsync(service.Id, token);
            Assert.AreEqual("Available", result.State);
            Assert.AreEqual(staggered ? 15L : 10L, result.RequestCount);
            Assert.AreEqual(staggered ? 260d : 240d, result.MeanDurationMilliseconds!.Value, 0.001);
            Assert.AreEqual(staggered ? 2d / 15d : 0.2d, result.ErrorRatio!.Value, 0.001);
            Assert.AreEqual(start, result.ObservedFrom);
            Assert.AreEqual(staggered ? start.AddSeconds(293) : start.AddMinutes(5), result.ObservedTo);

            if (staggered)
            {
                await using ServiceObservabilityDbContext mismatch = new(options);
                MetricRollupSeries? row = await mismatch.MetricRollupSeries.SingleAsync(x => x.InstanceId == instance && x.ResultVersion == 1, token);
                byte[] original = row.ResultPayload!;
                ResourceMetrics? changed = ResourceMetrics.Parser.ParseFrom(original);
                changed.ScopeMetrics[0].Metrics[0].Histogram.DataPoints[0].TimeUnixNano += 1_000_000_000;
                row.ResultPayload = changed.ToByteArray(); await mismatch.SaveChangesAsync(token);
                Assert.AreEqual("Incomplete", (await reader.ReadAsync(service.Id, token)).State);
                row.ResultPayload = original; await mismatch.SaveChangesAsync(token);
            }

            HttpMetricRangeReader rangeReader = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            if (!staggered)
            {
                Contracts.Services.ServiceHttpMetrics? range = await rangeReader.ReadAsync(service.Id, start, start.AddMinutes(5), token);
                Assert.AreEqual("Available", range.State);
                Assert.AreEqual(10L, range.RequestCount);
                Assert.AreEqual(240d, range.MeanDurationMilliseconds!.Value, 0.001);
                if (!cumulative)
                {
                    Contracts.Services.ServiceHttpMetrics partial = await rangeReader.ReadAsync(service.Id, start.AddMinutes(1), start.AddMinutes(2), token);
                    Assert.AreEqual("Incomplete", partial.State);
                }
            }

            await using (ServiceObservabilityDbContext db = new(options))
            {
                MetricRollupSeries? compressed = await db.MetricRollupSeries.SingleAsync(x => x.ResultVersion == 2, token);
                int? actualLength = compressed.UncompressedPayloadBytes;
                compressed.UncompressedPayloadBytes = 4 * 1024 * 1024 + 1;
                await db.SaveChangesAsync(token);
                Assert.AreEqual("Incomplete", (await reader.ReadAsync(service.Id, token)).State);
                compressed.UncompressedPayloadBytes = actualLength;
                await db.SaveChangesAsync(token);
            }

            await using (ServiceObservabilityDbContext db = new(options))
            {
                MetricRollupSeries? series = await db.MetricRollupSeries.SingleAsync(x => x.ResultVersion == 2, token);
                series.QualityFlags = (long)MetricRollupQuality.Overlap;
                await db.SaveChangesAsync(token);
            }
            Contracts.Services.ServiceHttpMetrics invalid = await reader.ReadAsync(service.Id, token);
            Assert.AreEqual("Incomplete", invalid.State);
            Assert.IsNull(invalid.MeanDurationMilliseconds);
            Assert.IsNull(invalid.ErrorRatio);
            Contracts.Services.ServiceHttpMetrics invalidRange = await rangeReader.ReadAsync(service.Id, start, start.AddMinutes(5), token);
            Assert.AreEqual("Incomplete", invalidRange.State);
        }, context.CancellationToken);
}
