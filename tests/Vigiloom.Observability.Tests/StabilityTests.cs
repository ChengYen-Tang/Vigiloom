using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Trace.V1;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Health;
using System.Data.Common;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Proto.Metrics.V1;
using StackExchange.Redis;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Health;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Tests.Fixtures;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class StabilityTests(TestContext context)
{
    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task ManySeriesReadCursorsInBatchesAndPreserveCumulativeTotals() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            CursorReads reads = new();
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150)).AddInterceptors(reads).Options;
            await using ServiceObservabilityDbContext db = new(options);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = await AddServiceAsync(db, now.AddDays(-1), token);
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(now.AddMinutes(-5));
            ulong start = (ulong)(minute - DateTimeOffset.UnixEpoch).Ticks * 100;
            ResourceMetrics resource = new() { Resource = new() };
            ScopeMetrics scope = new() { Scope = new() { Name = "http" } };
            Metric metric = new()
            {
                Name = "http.server.request.duration", Unit = "s",
                Histogram = new() { AggregationTemporality = AggregationTemporality.Cumulative }
            };
            const int series = 514;
            foreach (ulong count in new ulong[] { 3, 7, 7 })
            {
                db.ChangeTracker.Clear();
                // Straddle the lookup batch boundary, then mix a new series with existing cursors.
                MetricIngestion.MetricValue[] points = new MetricIngestion.MetricValue[count == 3 ? series - 1 : series];
                for (int i = 0; i < points.Length; i++)
                {
                    HistogramDataPoint point = new() { StartTimeUnixNano = start, TimeUnixNano = start + count * 1_000_000_000,
                        Count = count, Sum = count };
                    point.Attributes.Add(new KeyValue { Key = "http.route", Value = new AnyValue { StringValue = $"/v{i}" } });
                    point.ExplicitBounds.Add(2);
                    point.BucketCounts.Add([count, 0]);
                    points[i] = new(point, point.TimeUnixNano, start);
                }
                reads.Count = 0;
                await new StabilityMetricWriter(db).RecordAsync(service.Id, service.Id, null, resource, scope,
                    new(3, metric, points), now, new(), token);
                Assert.AreEqual(2, reads.Count);
                await db.SaveChangesAsync(token);
            }
            Assert.AreEqual(series, await db.StabilityMetricCursors.CountAsync(token));
            Assert.AreEqual(7L * series, (await db.StabilityMetrics.SingleAsync(token)).Requests);
        }, context.CancellationToken);

    private sealed class CursorReads : DbCommandInterceptor
    {
        internal int Count { get; set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("StabilityMetricCursors", StringComparison.Ordinal)) Count++;
            return ValueTask.FromResult(result);
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task IncidentPayloadsSurviveCompressionAndDowngrade() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            await using ServiceObservabilityDbContext db = new(options);
            const string previous = "20261221170030_RemoveInstanceLimitsAndAdmission";
            await db.Database.MigrateAsync(previous, token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = await AddServiceAsync(db, now.AddMinutes(-5), token);
            byte[] payload = new byte[8192];
            await db.Database.ExecuteSqlAsync($"INSERT INTO service.IncidentEvidence (ServiceId,Minute,Signal,Payload) VALUES ({service.Id},{now},1,{payload})", token);
            await db.Database.MigrateAsync(token);
            db.IncidentEvidence.Add(new IncidentEvidence { ServiceId = service.Id, Minute = now, Signal = 2, Payload = payload });
            await db.SaveChangesAsync(token);
            Assert.AreEqual(2, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM service.IncidentEvidence WHERE DATALENGTH(Payload)<8192").SingleAsync(token));
            foreach (IncidentEvidence row in await db.IncidentEvidence.AsNoTracking().ToArrayAsync(token))
                Assert.AreSequenceEqual(payload, row.Payload);
            await db.Database.MigrateAsync(previous, token);
            Assert.AreEqual(2, await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM service.IncidentEvidence WHERE Payload = {payload}").SingleAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [TestCategory("Integration")]
    public async Task SharedBufferRecordsLatestReceptionForEachServiceAndSignal()
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        await using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(endpoint);
        await using ConnectionMultiplexer otherConnection = await ConnectionMultiplexer.ConnectAsync(endpoint);
        CancellationToken token = context.CancellationToken;
        DiagnosticBuffer writer = new(connection, new());
        DiagnosticBuffer reader = new(otherConnection, new());
        Guid first = Guid.CreateVersion7();
        Guid second = Guid.CreateVersion7();
        DateTimeOffset now = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow).AddSeconds(10);
        DiagnosticBatch firstTrace = new(DiagnosticSignal.Trace, null, [1]);
        DiagnosticBatch secondMetric = new(DiagnosticSignal.Metric, null, [2]);
        DiagnosticBatch firstLog = new(DiagnosticSignal.Log, null, [3]);
        await writer.AppendExportAsync([(first, firstTrace), (second, secondMetric), (first, firstTrace), (first, firstLog)], now, null, token);
        await reader.AppendExportAsync([(first, firstTrace)], now.AddSeconds(-5), null, token);
        Assert.AreEqual(now, await reader.LastReceivedAsync(first, DiagnosticSignal.Trace, token));
        Assert.AreEqual(now, await reader.LastReceivedAsync(first, DiagnosticSignal.Log, token));
        Assert.AreEqual(now, await reader.LastReceivedAsync(second, DiagnosticSignal.Metric, token));
        Assert.IsNull(await reader.LastReceivedAsync(second, DiagnosticSignal.Trace, token));
        Assert.HasCount(2, (await reader.ReadMinuteAsync(first, now, token)).Batches);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task DiagnosticLimitDistinguishesFullMinutesFromOverflowAcrossWriters()
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        await using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(endpoint);
        StabilityOptions options = new() { BatchesPerMinute = 2 };
        DiagnosticBuffer first = new(connection, options), second = new(connection, options);
        CancellationToken token = context.CancellationToken;
        Guid service = Guid.CreateVersion7();
        DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow).AddMinutes(-1);
        DiagnosticBatch a = new(DiagnosticSignal.Trace, Guid.CreateVersion7(), [1]);
        DiagnosticBatch b = new(DiagnosticSignal.Trace, Guid.CreateVersion7(), [2]);
        await first.AppendExportAsync([(service, a), (service, b)], minute, null, token);
        await second.AppendExportAsync([(service, a), (service, b)], minute.AddSeconds(5), null, token);
        DiagnosticMinute full = await second.ReadMinuteAsync(service, minute, token);
        Assert.HasCount(2, full.Batches);
        Assert.IsFalse(full.Incomplete);
        await second.AppendExportAsync([(service, a with { Payload = [3] })], minute.AddSeconds(10), null, token);
        DiagnosticMinute overflow = await first.ReadMinuteAsync(service, minute, token);
        Assert.IsTrue(overflow.Incomplete);
        Assert.HasCount(2, overflow.Batches);
        Assert.DoesNotContain(x => x.Payload[0] == 3, overflow.Batches);

        // A new writer replaying a legacy entry must not hide a previous trim.
        long stamp = minute.ToUnixTimeSeconds() / 60;
        RedisKey oldKey = FormattableString.Invariant($"vigiloom:observation:diagnostics:v1:{service:N}:{stamp}");
        RedisKey newKey = FormattableString.Invariant($"vigiloom:observation:diagnostics:v2:{service:N}:{stamp}");
        StackExchange.Redis.IDatabase cache = connection.GetDatabase();
        await cache.KeyRenameAsync(newKey, oldKey);
        await cache.SortedSetRemoveRangeByRankAsync(oldKey, options.BatchesPerMinute, -1);
        await second.AppendExportAsync([(service, a)], minute.AddSeconds(15), null, token);
        DiagnosticMinute legacy = await second.ReadMinuteAsync(service, minute, token);
        Assert.IsTrue(legacy.Incomplete);
        Assert.HasCount(2, legacy.Batches);
        Assert.AreEqual(minute, legacy.Batches[0].ReceivedAt);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task RepeatedCumulativeExportAndDailyCompactionPreserveTotals() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = await AddServiceAsync(db, now.AddDays(-9), token);
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(now.AddMinutes(-5));
            ResourceMetrics resource = new() { Resource = new() };
            ScopeMetrics scope = new() { Scope = new() { Name = "http" } };
            Metric metric = new()
            {
                Name = "http.server.request.duration", Unit = "s",
                Histogram = new() { AggregationTemporality = AggregationTemporality.Cumulative }
            };
            ulong start = (ulong)(minute - DateTimeOffset.UnixEpoch).Ticks * 100;
            foreach ((ulong offset, ulong count) in new (ulong, ulong)[] { (10, 3), (20, 7), (20, 7) })
            {
                HistogramDataPoint point = new() { StartTimeUnixNano = start, TimeUnixNano = start + offset * 1_000_000_000,
                    Count = count, Sum = count };
                point.ExplicitBounds.Add(2);
                point.BucketCounts.Add([count, 0]);
                MetricIngestion.MetricGroup group = new(3, metric, [new(point, point.TimeUnixNano, start)]);
                await new StabilityMetricWriter(db).RecordAsync(service.Id, service.Id, null, resource, scope, group, now, new(), token);
                await db.SaveChangesAsync(token);
            }
            StabilityMetric measured = await db.StabilityMetrics.AsNoTracking().SingleAsync(token);
            Assert.AreEqual(7L, measured.Requests);
            Assert.AreEqual(7d, measured.Seconds);

            DateTimeOffset old = new(now.UtcDateTime.Date.AddDays(-4));
            db.StabilityMetrics.AddRange(
                new StabilityMetric { ServiceId = service.Id, Start = old.AddHours(1), Requests = 10, Seconds = 20, Errors = 2, RequestsWithStatus = 10 },
                new StabilityMetric { ServiceId = service.Id, Start = old.AddHours(2), Requests = 30, Seconds = 30, Errors = 1, RequestsWithStatus = 30, Abnormal = true });
            db.StabilityMetrics.Add(new StabilityMetric { ServiceId = service.Id, Start = old.AddDays(-400), Abnormal = true });
            db.IncidentEvidence.AddRange(
                new IncidentEvidence { ServiceId = service.Id, Minute = old.AddDays(-400), Signal = (byte)DiagnosticSignal.Trace, Payload = [8] },
                new IncidentEvidence { ServiceId = service.Id, Minute = old.AddHours(2), Signal = (byte)DiagnosticSignal.Trace, Payload = [7] });
            await db.SaveChangesAsync(token);
            StabilityMetricRetention retention = new(factory);
            await retention.RunAsync(token);
            await retention.RunAsync(token);
            StabilityMetric daily = await db.StabilityMetrics.AsNoTracking().SingleAsync(x => x.Daily, token);
            Assert.AreEqual(40L, daily.Requests);
            Assert.AreEqual(3L, daily.Errors);
            Assert.AreEqual(50d, daily.Seconds);
            Assert.IsTrue(await db.StabilityMetrics.AnyAsync(x => !x.Daily && x.Start == old.AddHours(2), token));
            Assert.IsFalse(await db.StabilityMetrics.AnyAsync(x => !x.Daily && x.Start == old.AddHours(1), token));
            ServiceHttpMetrics? result = await new StabilityReader(factory).ReadAsync(service.Id, old, old.AddDays(1), token);
            Assert.IsNotNull(result);
            Assert.AreEqual("Day", result.Resolution);
            Assert.AreEqual(40L, result.RequestCount);
            Assert.AreEqual(1250d, result.MeanDurationMilliseconds);
            Assert.HasCount(1, result.IncidentMinutes);
            Assert.AreEqual(30L, result.IncidentMinutes[0].Requests);
            Assert.IsFalse(await db.StabilityMetrics.AnyAsync(x => x.Start == old.AddDays(-400), token));
            Assert.AreEqual(old.AddHours(2), await db.IncidentEvidence.AsNoTracking().Select(x => x.Minute).SingleAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(false, 6L)]
    [DataRow(true, 4L)]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task LateDeltaFillsHistoryAndRetriesAreCountedOnce(bool legacyCursor, long expected)
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        return ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            using ConnectionMultiplexer firstConnection = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            using ConnectionMultiplexer secondConnection = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow.AddMinutes(-6));
            MonitoredService service = await AddServiceAsync(db, minute.AddMinutes(-1), token);
            MetricExport first = new(factory, new RecordingCandidateObserver(), new DiagnosticBuffer(firstConnection, new()));
            MetricExport second = new(factory, new RecordingCandidateObserver(), new DiagnosticBuffer(secondConnection, new()));
            await ExportAsync(first, ResourceFor("node", minute, 1));
            ResourceMetrics latest = ResourceFor("node", minute.AddMinutes(2), 3);
            await ExportAsync(first, latest);

            if (legacyCursor)
            {
                StabilityMetricCursor cursor = await db.StabilityMetricCursors.SingleAsync(token);
                cursor.Point = latest.ScopeMetrics[0].Metrics[0].Histogram.DataPoints[^1].ToByteArray();
                cursor.DeltaIntervals = null;
                await db.SaveChangesAsync(token);
                // The previous version only saved the latest point. Replaying covered history must not inflate it.
                await ExportAsync(second, latest);
            }

            ResourceMetrics late = ResourceFor("node", minute.AddMinutes(1), 2);
            await ExportAsync(second, late);
            await ExportAsync(first, late);
            StabilityMetric[] rows = await db.StabilityMetrics.AsNoTracking().OrderBy(row => row.Start).ToArrayAsync(token);
            Assert.AreEqual(expected, rows.Sum(row => row.Requests));
            Assert.AreEqual(legacyCursor ? 0L : 2L, rows.Where(row => row.Start == minute.AddMinutes(1)).Sum(row => row.Requests));
            Assert.AreEqual(3L, rows.Single(row => row.Start == minute.AddMinutes(2)).Requests);

            ResourceMetrics newest = ResourceFor("node", minute.AddMinutes(4), 1);
            ResourceMetrics delayed = ResourceFor("node", minute.AddMinutes(3), 1);
            await ExportAsync(second, newest);
            await ExportAsync(first, delayed);
            await ExportAsync(second, delayed);

            ResourceMetrics overlapping = ResourceFor("node", minute.AddMinutes(4), 1);
            HistogramDataPoint overlap = overlapping.ScopeMetrics[0].Metrics[0].Histogram.DataPoints[0];
            overlap.StartTimeUnixNano += 50_000_000;
            overlap.TimeUnixNano += 50_000_000;
            await ExportAsync(first, overlapping);

            if (legacyCursor)
            {
                // A downgrade followed by an upgrade discards the new column but preserves the old snapshot.
                await db.StabilityMetricCursors.ExecuteUpdateAsync(update =>
                    update.SetProperty(row => row.DeltaIntervals, (byte[]?)null), token);
                await ExportAsync(second, newest);
                await ExportAsync(first, delayed);
            }

            ServiceHttpMetrics? result = await new StabilityReader(factory).ReadAsync(service.Id, minute, minute.AddMinutes(5), token);
            Assert.IsNotNull(result);
            Assert.AreEqual(expected + 2, result.RequestCount);
            Assert.AreEqual(expected + 2, result.Buckets.Sum(row => row.Errors));

            async Task ExportAsync(MetricExport exporter, ResourceMetrics resource)
            {
                ExportMetricsServiceRequest request = new() { ResourceMetrics = { resource } };
                Assert.AreEqual(ExportStatus.Complete, (await exporter.WriteAsync(false, request, token)).Status);
            }
        }, context.CancellationToken);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task DeltaRetryAfterBinaryRollbackWithTheSameDatabaseIsNotRecounted()
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        return ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow.AddMinutes(-4));
            MonitoredService service = await AddServiceAsync(db, minute.AddMinutes(-1), token);
            MetricExport exporter = new(factory, new RecordingCandidateObserver(), new DiagnosticBuffer(redis, new()));
            await ExportAsync(ResourceFor("node", minute, 1));

            // Model the legacy writer counting a point with the newer database schema still in place.
            DateTimeOffset secondMinute = minute.AddMinutes(1);
            ResourceMetrics second = ResourceFor("node", secondMinute, 1);
            HistogramDataPoint point = second.ScopeMetrics[0].Metrics[0].Histogram.DataPoints[0];
            StabilityMetricCursor cursor = await db.StabilityMetricCursors.SingleAsync(token);
            Assert.IsNotNull(cursor.DeltaIntervals);
            cursor.LastAt = DateTimeOffset.UnixEpoch.AddTicks((long)(point.TimeUnixNano / 100));
            cursor.Point = point.ToByteArray();
            db.StabilityMetrics.Add(new() { ServiceId = service.Id, InstanceId = cursor.InstanceId,
                Start = secondMinute, HasHttpData = true, Requests = 1, Errors = 1, RequestsWithStatus = 1, Seconds = point.Sum });
            await db.SaveChangesAsync(token);

            await ExportAsync(second);
            Assert.AreEqual(1L, await db.StabilityMetrics.AsNoTracking().Where(row => row.Start == secondMinute)
                .Select(row => row.Requests).SingleAsync(token));

            await ExportAsync(ResourceFor("node", minute.AddMinutes(2), 1));
            await ExportAsync(second);
            ServiceHttpMetrics? result = await new StabilityReader(factory).ReadAsync(service.Id, minute, minute.AddMinutes(3), token);
            Assert.IsNotNull(result);
            Assert.AreEqual(3L, result.RequestCount);
            Assert.AreEqual(3L, result.Buckets.Sum(row => row.Errors));

            async Task ExportAsync(ResourceMetrics resource)
            {
                ExportMetricsServiceRequest request = new() { ResourceMetrics = { resource } };
                Assert.AreEqual(ExportStatus.Complete, (await exporter.WriteAsync(false, request, token)).Status);
            }
        }, context.CancellationToken);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task SharedBufferAndTwoWorkersCaptureOneCopyOfIncidentEvidence(bool self)
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        return ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            using ConnectionMultiplexer sender = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            using ConnectionMultiplexer receiver = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow.AddMinutes(-3));
            DateTimeOffset old = new(minute.UtcDateTime.Date.AddDays(-4).AddHours(12));
            MonitoredService service = await AddServiceAsync(db, old.AddMinutes(-5), token, self);
            Guid? instance = self ? await AddInstanceAsync(db, service.Id, "self-node", token) : null;
            HealthTarget target = new(service.Id, instance, "http://health.example/ready", 30, 5, 3, 2, old);
            byte state = self ? (byte)EvaluatedHealth.Unknown : (byte)EvaluatedHealth.Unhealthy;
            byte reason = self ? HealthIntervalHistory.MissingEvidence : (byte)0;
            db.HealthTargets.Add(target);
            HealthStateInterval previous = new(target.Id, state, reason, old);
            previous.Close(old.AddMinutes(1));
            db.HealthStateIntervals.AddRange(previous, new(target.Id, state, reason, minute));
            db.StabilityMetrics.Add(new() { ServiceId = service.Id, InstanceId = instance, Start = old, Requests = 2 });
            await db.SaveChangesAsync(token);
            StabilityOptions options = new();
            DiagnosticBuffer first = new(sender, options), second = new(receiver, options);
            ulong nanos = (ulong)minute.ToUnixTimeMilliseconds() * 1_000_000;
            Span span = new() { Name = "GET /orders", Status = new() { Code = Status.Types.StatusCode.Error },
                StartTimeUnixNano = nanos, EndTimeUnixNano = nanos + 2_000_000,
                SpanId = ByteString.CopyFrom(Enumerable.Repeat((byte)4, 8).ToArray()),
                TraceId = ByteString.CopyFrom(Enumerable.Repeat((byte)7, 16).ToArray()) };
            ExportTraceServiceRequest traces = new()
            {
                ResourceSpans = { new ResourceSpans { ScopeSpans = { new ScopeSpans { Spans = { span } } } } }
            };
            DiagnosticBatch batch = new(DiagnosticSignal.Trace, instance, traces.ToByteArray());
            await first.AppendExportAsync([(service.Id, batch)], minute, null, token);
            await second.AppendExportAsync([(service.Id, batch)], minute, null, token);
            Assert.HasCount(1, (await second.ReadMinuteAsync(service.Id, minute, token)).Batches);
            ExportLogsServiceRequest logs = new()
            {
                ResourceLogs = { new ResourceLogs { ScopeLogs = { new ScopeLogs { LogRecords = {
                    new OpenTelemetry.Proto.Logs.V1.LogRecord { Body = new() { StringValue = "Database unavailable" },
                        TraceId = span.TraceId }
                } } } } }
            };
            DateTimeOffset logReceipt = minute.AddMinutes(1).AddSeconds(45);
            await second.AppendExportAsync([(service.Id, new(DiagnosticSignal.Log, null, logs.ToByteArray()))], logReceipt, null, token);
            await first.AppendExportAsync([(service.Id, new(DiagnosticSignal.Log, null, new byte[262_145]))], minute.AddMinutes(-1), null, token);
            DateTimeOffset expired = minute.AddMinutes(-options.BufferMinutes - 2);
            await first.AppendExportAsync([(service.Id, batch)], expired, null, token);
            Assert.IsEmpty((await second.ReadMinuteAsync(service.Id, expired, token)).Batches);

            DiagnosticBuffer restarted = new(receiver, options);
            IncidentEvidenceWorker worker1 = new(factory, first, options, TimeProvider.System, [], NullLogger<IncidentEvidenceWorker>.Instance);
            IncidentEvidenceWorker worker2 = new(factory, restarted, options, TimeProvider.System, [], NullLogger<IncidentEvidenceWorker>.Instance);
            await Task.WhenAll(worker1.CollectAsync(token), worker2.CollectAsync(token));
            IncidentEvidence evidence = await db.IncidentEvidence.AsNoTracking().SingleAsync(x => x.Signal == (byte)DiagnosticSignal.Trace, token);
            Assert.AreSequenceEqual(batch.Payload, evidence.Payload);
            ServiceEvidencePage<ServiceIncidentEvidence> retained = await new StabilityReader(factory)
                .EvidenceAsync(service.Id, minute.AddMinutes(-1), minute.AddMinutes(2), 1, token);
            Assert.HasCount(2, retained.Items);
            Assert.AreEqual(retained.Items[0].TraceId, retained.Items[1].TraceId);
            Assert.IsTrue(retained.Truncated);
            ServiceEvidenceReader evidenceReader = new(new LegacyLogs([]), factory);
            ServiceTraceEvidence linkedSpan = Assert.ContainsSingle((await evidenceReader.TracesAsync(service.Id,
                minute, minute.AddMinutes(1), 1, token, instance, Convert.ToHexStringLower(span.TraceId.Span))).Items);
            Assert.AreEqual(span.Name, linkedSpan.Name);
            Assert.AreEqual(instance, linkedSpan.InstanceId);
            Assert.IsEmpty((await evidenceReader.TracesAsync(service.Id, minute, minute.AddMinutes(1), 1,
                token, Guid.CreateVersion7())).Items);
            ServiceEvidencePage<ServiceLogEvidence> traceLogs = await evidenceReader.LogsAsync(service.Id, logReceipt.AddSeconds(-15),
                minute.AddMinutes(2), 1, Convert.ToHexStringLower(span.TraceId.Span), token);
            ServiceLogEvidence linkedLog = Assert.ContainsSingle(traceLogs.Items);
            Assert.AreEqual("Database unavailable", linkedLog.Body);
            Assert.AreEqual(logReceipt, linkedLog.OccurredAt);
            Assert.IsFalse(linkedLog.ReceivedTimeApproximate);
            ServiceEvidencePage<ServiceLogEvidence> otherTrace = await evidenceReader.LogsAsync(service.Id, minute.AddMinutes(-5),
                minute.AddMinutes(-4), 1, new string('1', 32), token);
            Assert.IsEmpty(otherTrace.Items);
            Assert.IsFalse(otherTrace.Incomplete);
            DateTimeOffset missing = await db.IncidentEvidence.Where(x => x.ServiceId == service.Id &&
                x.Signal == 0 && x.Payload == new byte[] { 1 }).MinAsync(x => x.Minute, token);
            Assert.IsTrue((await evidenceReader.LogsAsync(service.Id, missing.AddSeconds(30),
                missing.AddMinutes(1), 1, null, token, instance)).Incomplete);
            Assert.IsTrue((await evidenceReader.TracesAsync(service.Id, missing.AddSeconds(30),
                missing.AddMinutes(1), 1, token, instance)).Incomplete);
            StabilityMetricRetention retention = new(factory);
            await retention.RunAsync(token);
            await retention.RunAsync(token);
            Assert.AreEqual(1, await db.StabilityMetrics.CountAsync(x => x.Daily, token));
            Assert.IsTrue(await db.StabilityMetrics.AnyAsync(x => x.Start == old && !x.Daily && x.Abnormal, token));
            ServiceHealthHistory? history = await new HealthHistoryReader(factory).ReadAsync(service.Id, old, old.AddMinutes(1), token);
            Assert.IsNotNull(history);
            Assert.AreEqual(ServiceHealthState.Unhealthy, Assert.ContainsSingle(history.Intervals).State);
            long pages = await db.Database.SqlQueryRaw<long>("""
                SELECT COALESCE(SUM([used_page_count]), 0) AS [Value] FROM sys.dm_db_partition_stats
                WHERE [object_id] = OBJECT_ID(N'service.IncidentEvidence')
                """).SingleAsync(token);
            int cachedBytes = traces.CalculateSize() + logs.CalculateSize();
            context.WriteLine($"Incident archive: SQL {pages * 8} KiB, 2 payload rows ({cachedBytes} payload bytes), " +
                $"3 capture markers; Garnet {cachedBytes} unique trace/log payload bytes.");


        }, context.CancellationToken);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task AuthorizedOtlpExportWithTwoReplicasKeepsMinuteTotalsAndReducesSqlSpace()
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        // A reset deletes rows but can leave allocated pages from earlier tests in these indexes.
        return SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using ConnectionMultiplexer first = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            using ConnectionMultiplexer second = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            await db.Database.MigrateAsync(token);
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow.AddMinutes(-3));
            MonitoredService service = await AddServiceAsync(db, minute.AddMinutes(-5), token);
            ExportMetricsServiceRequest request = new() { ResourceMetrics = {
                ResourceFor("node-a", minute, 120), ResourceFor("node-b", minute, 120)
            } };
            MetricExport legacy = new(factory, new RecordingCandidateObserver());
            Assert.AreEqual(ExportStatus.Complete, (await legacy.WriteAsync(false, request, token)).Status);
            Assert.AreEqual(240, await db.MetricPoints.CountAsync(token));
            const string legacyUsage = """
                SELECT COALESCE(SUM([used_page_count]), 0) AS [Value] FROM sys.dm_db_partition_stats
                WHERE [object_id] IN (OBJECT_ID(N'service.MetricPoints'), OBJECT_ID(N'service.MetricContexts'),
                    OBJECT_ID(N'service.MetricWindowRevisions'))
                """;
            const string currentUsage = """
                SELECT COALESCE(SUM([used_page_count]), 0) AS [Value] FROM sys.dm_db_partition_stats
                WHERE [object_id] IN (OBJECT_ID(N'service.StabilityMetrics'), OBJECT_ID(N'service.StabilityMetricCursors'))
                """;
            long legacyPages = await db.Database.SqlQueryRaw<long>(legacyUsage).SingleAsync(token);
            StabilityOptions policy = new();
            MetricExport sender = new(factory, new RecordingCandidateObserver(), new DiagnosticBuffer(first, policy));
            DiagnosticBuffer otherBuffer = new(second, policy);
            MetricExport receiver = new(factory, new RecordingCandidateObserver(), otherBuffer);
            Assert.AreEqual(ExportStatus.Complete, (await sender.WriteAsync(false, request, token)).Status);
            Assert.AreEqual(ExportStatus.Complete, (await receiver.WriteAsync(false, request, token)).Status);
            Assert.AreEqual(240, await db.MetricPoints.CountAsync(token));
            Assert.AreEqual(2, await db.StabilityMetrics.CountAsync(token));
            Assert.AreEqual(2, await db.StabilityMetricCursors.CountAsync(token));
            ServiceHttpMetrics? total = await new StabilityReader(factory).ReadAsync(service.Id, minute, minute.AddMinutes(1), token);
            Assert.IsNotNull(total);
            Assert.AreEqual(240L, total.RequestCount);
            Assert.AreEqual(100d, total.MeanDurationMilliseconds!.Value, 0.001);
            Assert.AreEqual(1d, total.ErrorRatio);
            Assert.AreEqual(200d, total.P95Milliseconds);
            Assert.HasCount(1, total.Buckets);
            Assert.AreEqual(240L, total.Buckets[0].Errors);
            long currentPages = await db.Database.SqlQueryRaw<long>(currentUsage).SingleAsync(token);
            IReadOnlyList<DiagnosticBatch> cached = (await otherBuffer.ReadMinuteAsync(service.Id, DateTimeOffset.UtcNow, token)).Batches;
            if (cached.Count == 0)
                cached = (await otherBuffer.ReadMinuteAsync(service.Id, DateTimeOffset.UtcNow.AddMinutes(-1), token)).Batches;
            Assert.HasCount(2, cached);
            long payloadBytes = cached.Sum(x => (long)x.Payload.Length);
            Assert.IsLessThan(legacyPages, currentPages);
            context.WriteLine($"240 points / 2 source instances / 1 UTC minute: legacy SQL {legacyPages * 8} KiB, " +
                $"stability SQL {currentPages * 8} KiB, Garnet payload {payloadBytes} bytes.");
            DateTimeOffset previousMinute = minute.AddMinutes(-1);
            ExportMetricsServiceRequest earlier = new() { ResourceMetrics = {
                ResourceFor("node-a", previousMinute, 25), ResourceFor("node-b", previousMinute, 25)
            } };
            Assert.AreEqual(ExportStatus.Complete, (await legacy.WriteAsync(false, earlier, token)).Status);
            ServiceHttpMetrics combined = await new StabilityReader(factory).ReadRangeAsync(service.Id, previousMinute,
                minute.AddMinutes(1), new HttpMetricRangeReader(factory), token);
            Assert.AreEqual(290L, combined.RequestCount);
            Assert.AreEqual(100d, combined.MeanDurationMilliseconds!.Value, 0.001);
            Assert.AreEqual(1d, combined.ErrorRatio);
            Assert.IsNull(combined.P95Milliseconds);
        }, context.CancellationToken);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task FirstHttpExportUsesEarliestAcceptedMinuteAcrossInstances(bool newestFirst)
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        return ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset first = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow.AddMinutes(-5));
            MonitoredService service = await AddServiceAsync(db, first.AddMinutes(-5), token);
            ResourceMetrics older = ResourceFor("old", first, 5);
            ResourceMetrics newer = ResourceFor("new", first.AddMinutes(1), 10);
            ExportMetricsServiceRequest request = new();
            ResourceMetrics[] ordered = newestFirst ? [newer, older] : [older, newer];
            request.ResourceMetrics.Add(ordered);
            MetricExport export = new(factory, new RecordingCandidateObserver(), new DiagnosticBuffer(redis, new()));
            Assert.AreEqual(ExportStatus.Complete, (await export.WriteAsync(false, request, token)).Status);
            Assert.AreEqual(first, await db.StabilityServiceStates.Select(x => x.FirstHttpMinute).SingleAsync(token));
            ServiceHttpMetrics? result = await new StabilityReader(factory).ReadAsync(service.Id, first, first.AddMinutes(2), token);
            Assert.IsNotNull(result);
            Assert.AreEqual(15L, result.RequestCount);
            Assert.HasCount(2, result.Buckets);
        }, context.CancellationToken);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task RetainedIncidentLimitCountsCompleteMinutesAcrossInstances() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset day = new(DateTime.UtcNow.Date.AddDays(-4));
            MonitoredService service = await AddServiceAsync(db, day.AddDays(-1), token);
            Guid first = await AddInstanceAsync(db, service.Id, "first", token);
            Guid second = await AddInstanceAsync(db, service.Id, "second", token);
            for (int index = 0; index <= 1000; index++)
            {
                DateTimeOffset minute = day.AddMinutes(index);
                db.StabilityMetrics.AddRange(
                    new StabilityMetric { ServiceId = service.Id, InstanceId = first, Start = minute, Requests = 1, Abnormal = true },
                    new StabilityMetric { ServiceId = service.Id, InstanceId = second, Start = minute, Requests = 2 });
            }
            await db.SaveChangesAsync(token);
            await new StabilityMetricRetention(factory).RunAsync(token);
            ServiceHttpMetrics? result = await new StabilityReader(factory).ReadAsync(service.Id, day, day.AddDays(1), token);
            Assert.IsNotNull(result);
            Assert.IsTrue(result.IncidentMinutesTruncated);
            Assert.HasCount(1000, result.IncidentMinutes);
            Assert.AreEqual(day.AddMinutes(1), result.IncidentMinutes[0].Start);
            Assert.IsTrue(result.IncidentMinutes.All(x => x.Requests == 3));
            Assert.AreEqual(3003L, result.RequestCount);
        }, context.CancellationToken);

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task RelatedLogsPageMergesArchivedAndLegacyEvidenceByEventTime() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow.AddMinutes(-5));
            MonitoredService service = await AddServiceAsync(db, minute.AddMinutes(-5), token);
            Guid archiveNode = await AddInstanceAsync(db, service.Id, "archive-node", token);
            Guid legacyNode = await AddInstanceAsync(db, service.Id, "legacy-node", token);
            ByteString trace = ByteString.CopyFrom(Enumerable.Repeat((byte)2, 16).ToArray());
            string traceHex = Convert.ToHexStringLower(trace.Span);
            ScopeLogs scope = new();
            for (int index = 1; index <= 25; index++)
                scope.LogRecords.Add(new OpenTelemetry.Proto.Logs.V1.LogRecord
                {
                    Body = new() { StringValue = $"archived {index}" }, TraceId = trace,
                    TimeUnixNano = (ulong)minute.AddSeconds(index).ToUnixTimeMilliseconds() * 1_000_000
                });
            ExportLogsServiceRequest archive = new() { ResourceLogs = { new ResourceLogs { ScopeLogs = { scope } } } };
            byte[] payload = archive.ToByteArray();
            db.IncidentEvidence.Add(new() { ServiceId = service.Id, InstanceId = archiveNode, Minute = minute.AddMinutes(2),
                Signal = (byte)DiagnosticSignal.Log, Payload = payload,
                FirstLogAt = minute.AddSeconds(1), LastLogAt = minute.AddSeconds(25) });
            DateTimeOffset later = minute.AddMinutes(3);
            db.IncidentEvidence.Add(new() { ServiceId = service.Id, Minute = minute.AddMinutes(-1), Payload = [1] });
            db.IncidentEvidence.Add(new() { ServiceId = service.Id, Minute = minute.AddMinutes(1), Payload = [1] });
            scope.LogRecords.Clear();
            scope.LogRecords.Add(new OpenTelemetry.Proto.Logs.V1.LogRecord
            {
                TimeUnixNano = (ulong)later.ToUnixTimeMilliseconds() * 1_000_000
            });
            byte[] unrelated = archive.ToByteArray();
            for (int index = 0; index < 513; index++)
                db.IncidentEvidence.Add(new() { ServiceId = service.Id, Minute = later,
                    Signal = (byte)DiagnosticSignal.Log, Payload = unrelated, FirstLogAt = later, LastLogAt = later });
            await db.SaveChangesAsync(token);
            OpenTelemetry.Proto.Logs.V1.LogRecord oldRecord = new() { Body = new() { StringValue = "legacy" } };
            TelemetryLog old = new(legacyNode, minute.AddSeconds(26), minute.AddSeconds(26), false, false, traceHex, null,
                0, oldRecord.ToByteArray());
            ServiceEvidenceReader reader = new(new LegacyLogs([old]), factory);
            ServiceEvidencePage<ServiceLogEvidence> archived = await reader.LogsAsync(service.Id, minute, minute.AddMinutes(1), 1, traceHex, token, archiveNode);
            Assert.HasCount(25, archived.Items);
            Assert.IsFalse(archived.Incomplete);
            Assert.IsFalse((await reader.TracesAsync(service.Id, minute, minute.AddMinutes(1), 1, token, archiveNode)).Incomplete);
            Assert.IsTrue(archived.Items.All(item => item.InstanceId == archiveNode));
            Assert.IsFalse(archived.HasMore);
            ServiceEvidencePage<ServiceLogEvidence> legacy = await reader.LogsAsync(service.Id, minute, minute.AddMinutes(1), 1, traceHex, token, legacyNode);
            Assert.AreEqual("legacy", Assert.ContainsSingle(legacy.Items).Body);
            ServiceEvidencePage<ServiceLogEvidence> first = await reader.LogsAsync(service.Id, minute, minute.AddMinutes(1), 1, traceHex, token);
            Assert.HasCount(25, first.Items);
            Assert.AreEqual("legacy", first.Items[0].Body);
            Assert.AreEqual("archived 25", first.Items[1].Body);
            Assert.IsTrue(first.HasMore);
            ServiceEvidencePage<ServiceLogEvidence> second = await reader.LogsAsync(service.Id, minute, minute.AddMinutes(1), 2, traceHex, token);
            Assert.AreEqual("archived 1", Assert.ContainsSingle(second.Items).Body);
            Assert.IsFalse(second.HasMore);

            scope.LogRecords.Clear();
            scope.LogRecords.Add(new OpenTelemetry.Proto.Logs.V1.LogRecord { TraceId = trace });
            db.IncidentEvidence.Add(new() { ServiceId = service.Id, Minute = later,
                Signal = (byte)DiagnosticSignal.Log, Payload = archive.ToByteArray() });
            await db.SaveChangesAsync(token);
            ServiceEvidencePage<ServiceLogEvidence> approximate = await reader.LogsAsync(service.Id, later.AddSeconds(30),
                later.AddMinutes(1), 1, traceHex, token);
            Assert.IsTrue(Assert.ContainsSingle(approximate.Items).ReceivedTimeApproximate);
        }, context.CancellationToken);

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task LateMetricReevaluatesCurrentMinuteAndMissingMinuteIsIncomplete()
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        return ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow.AddMinutes(-5));
            MonitoredService service = await AddServiceAsync(db, minute.AddMinutes(-5), token);
            Guid firstInstance = await AddInstanceAsync(db, service.Id, "node-a", token);
            Guid secondInstance = await AddInstanceAsync(db, service.Id, "node-b", token);
            byte[] originalVersion = service.Version;
            StabilityMetric first = new() { ServiceId = service.Id, InstanceId = firstInstance, Start = minute, Requests = 15 };
            db.StabilityMetrics.Add(first);
            await db.SaveChangesAsync(token);
            Transitions sink = new();
            StabilityOptions options = new() { CpuUtilizationThreshold = 0.8, MemoryBytesThreshold = 1024 };
            IncidentEvidenceWorker worker = new(factory, new DiagnosticBuffer(redis, options), options, TimeProvider.System,
                [sink], NullLogger<IncidentEvidenceWorker>.Instance);
            await worker.CollectAsync(token);
            Assert.IsEmpty(sink.Items);
            first.Abnormal = true;
            first.PeakCpu = 0.9;
            await db.SaveChangesAsync(token);
            await worker.CollectAsync(token);
            await worker.CollectAsync(token);
            Assert.HasCount(1, sink.Items);
            Assert.AreEqual(ServiceHealthState.Degraded, sink.Items[0].State);
            Assert.IsTrue(sink.Items[0].FromMetrics);

            StabilityMetric later = new() { ServiceId = service.Id, InstanceId = firstInstance, Start = minute.AddMinutes(2), PeakMemory = 512 };
            db.StabilityMetrics.Add(later);
            await db.SaveChangesAsync(token);
            await worker.CollectAsync(token);
            Assert.HasCount(1, sink.Items);
            db.StabilityMetrics.Add(new() { ServiceId = service.Id, InstanceId = secondInstance, Start = later.Start, PeakCpu = 0.4 });
            await db.SaveChangesAsync(token);
            await worker.CollectAsync(token);
            Assert.HasCount(1, sink.Items);
            later.PeakCpu = 0.5;
            await db.SaveChangesAsync(token);
            await worker.CollectAsync(token);
            Assert.HasCount(2, sink.Items);
            Assert.AreEqual(ServiceHealthState.Healthy, sink.Items[1].State);
            ServiceHttpMetrics? result = await new StabilityReader(factory).ReadAsync(service.Id, minute, minute.AddMinutes(3), token);
            Assert.IsNotNull(result);
            Assert.IsTrue(result.Incomplete);
            byte[] after = await db.Services.AsNoTracking().Where(x => x.Id == service.Id).Select(x => x.Version).SingleAsync(token);
            Assert.AreSequenceEqual(originalVersion, after, "Metric evaluation must keep Health Checks' service version valid.");
        }, context.CancellationToken);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    [DataRow(false)]
    [DataRow(true)]
    public Task RetiringLastBreachedInstanceClosesAlertWithoutNewMetrics(bool hasPreviouslyEvaluatedPeer)
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        return ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow.AddMinutes(-4));
            MonitoredService service = await AddServiceAsync(db, minute.AddMinutes(-5), token);
            Guid instance = await AddInstanceAsync(db, service.Id, "node", token);
            db.StabilityMetrics.Add(new() { ServiceId = service.Id, InstanceId = instance, Start = minute, PeakCpu = 0.9 });
            if (hasPreviouslyEvaluatedPeer)
            {
                Guid peer = await AddInstanceAsync(db, service.Id, "peer", token);
                db.StabilityMetrics.Add(new() { ServiceId = service.Id, InstanceId = peer, Start = minute.AddMinutes(1), PeakCpu = 0.5 });
            }
            await db.SaveChangesAsync(token);
            Transitions sink = new();
            StabilityOptions options = new() { CpuUtilizationThreshold = 0.8 };
            DiagnosticBuffer buffer = new(redis, options);
            IncidentEvidenceWorker worker = new(factory, buffer, options, TimeProvider.System, [sink],
                NullLogger<IncidentEvidenceWorker>.Instance);
            await worker.CollectAsync(token);
            HealthTransition alert = Assert.ContainsSingle(sink.Items);
            Assert.AreEqual(ServiceHealthState.Degraded, alert.State);

            DateTimeOffset retiredAt = DateTimeOffset.UtcNow;
            await db.Instances.Where(x => x.Id == instance).ExecuteUpdateAsync(setters =>
                setters.SetProperty(x => x.RetiredAt, retiredAt), token);
            // Simulate the last sample aging out of the worker's candidate window.
            await db.StabilityMetrics.Where(x => x.InstanceId == instance).ExecuteDeleteAsync(token);
            IncidentEvidenceWorker second = new(factory, buffer, options, TimeProvider.System, [sink],
                NullLogger<IncidentEvidenceWorker>.Instance);
            await Task.WhenAll(worker.CollectAsync(token), second.CollectAsync(token));

            Assert.HasCount(2, sink.Items);
            HealthTransition closed = sink.Items[1];
            Assert.AreEqual(ServiceHealthState.Healthy, closed.State);
            Assert.AreEqual(alert.Generation + 1, closed.Generation);
            Assert.IsGreaterThanOrEqualTo(retiredAt, closed.ObservedAt);
            Assert.AreEqual((byte)0, await db.StabilityServiceStates.AsNoTracking().Select(x => x.Causes).SingleAsync(token));
        }, context.CancellationToken);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task HistoricalJoinUsesTheFirstHttpMinuteAfterDailyCompaction() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset day = new(DateTime.UtcNow.Date.AddDays(-4));
            DateTimeOffset cutover = day.AddHours(12);
            MonitoredService service = await AddServiceAsync(db, day.AddDays(-1), token);
            Guid instance = await AddInstanceAsync(db, service.Id, "node", token);
            MetricExport legacy = new(factory, new RecordingCandidateObserver());
            ExportMetricsServiceRequest before = new() { ResourceMetrics = { ResourceFor("node", cutover.AddMinutes(-1), 5) } };
            Assert.AreEqual(ExportStatus.Complete, (await legacy.WriteAsync(false, before, token)).Status);
            ResourceMetrics resource = ResourceFor("node", cutover, 10);
            ScopeMetrics scope = Assert.ContainsSingle(resource.ScopeMetrics);
            Assert.IsTrue(MetricIngestion.TryPrepare(resource, scope, Assert.ContainsSingle(scope.Metrics), out MetricIngestion.MetricGroup? data));
            Assert.IsNotNull(data);
            await new StabilityMetricWriter(db).RecordAsync(service.Id, service.Id, instance, resource, scope, data, cutover.AddMinutes(1), new(), token);
            await db.SaveChangesAsync(token);

            ResourceMetrics delayed = ResourceFor("node", cutover.AddMinutes(-1), 5);
            ScopeMetrics delayedScope = Assert.ContainsSingle(delayed.ScopeMetrics);
            delayedScope.Scope.Name = "another-meter";
            Assert.IsTrue(MetricIngestion.TryPrepare(delayed, delayedScope, Assert.ContainsSingle(delayedScope.Metrics),
                out MetricIngestion.MetricGroup? delayedData));
            Assert.IsNotNull(delayedData);
            await new StabilityMetricWriter(db).RecordAsync(service.Id, service.Id, instance, delayed, delayedScope, delayedData,
                cutover.AddMinutes(2), new(), token);
            await db.SaveChangesAsync(token);
            Assert.AreEqual(cutover, await db.StabilityServiceStates.AsNoTracking().Select(x => x.FirstHttpMinute).SingleAsync(token));
            Assert.IsFalse(await db.StabilityMetrics.AnyAsync(x => x.Start < cutover, token));

            await new StabilityMetricRetention(factory).RunAsync(token);
            Assert.AreEqual(day, await db.StabilityMetrics.AsNoTracking().Where(x => x.Daily).Select(x => x.Start).SingleAsync(token));
            ServiceHttpMetrics combined = await new StabilityReader(factory).ReadRangeAsync(service.Id, day, day.AddDays(1),
                new HttpMetricRangeReader(factory), token);
            Assert.AreEqual(15L, combined.RequestCount);
            Assert.AreEqual(1d, combined.ErrorRatio);
        }, context.CancellationToken);

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task IndependentErrorAndSlowTracesPersistWithoutServiceIncident()
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        return SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            await db.Database.MigrateAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = await AddServiceAsync(db, now.AddMinutes(-5), token);
            ulong start = (ulong)now.AddSeconds(-10).ToUnixTimeMilliseconds() * 1_000_000;
            Span SpanFor(byte trace, byte span, ulong duration) => new()
            {
                Name = $"Span {span}", TraceId = ByteString.CopyFrom(Enumerable.Repeat(trace, 16).ToArray()),
                SpanId = ByteString.CopyFrom(Enumerable.Repeat(span, 8).ToArray()), Kind = Span.Types.SpanKind.Server,
                StartTimeUnixNano = start, EndTimeUnixNano = start + duration
            };
            Span error = SpanFor(1, 1, 10_000_000);
            error.Status = new() { Code = Status.Types.StatusCode.Error };
            Span related = SpanFor(1, 2, 2_000_000_000);
            Span slow = SpanFor(2, 3, 2_000_000_000);
            Span normal = SpanFor(3, 4, 10_000_000);
            ExportTraceServiceRequest request = new()
            {
                ResourceSpans = { new ResourceSpans { Resource = ResourceFor("node", now, 0).Resource,
                    ScopeSpans = { new ScopeSpans { Spans = { related, slow, normal } },
                        new ScopeSpans { Scope = new() { Name = "child" }, Spans = { error } } } } }
            };
            DiagnosticBuffer buffer = new(redis, new());
            TraceEvidenceDelivery timeline = new();
            TraceExport export = new(factory, new RecordingCandidateObserver(), timeline, buffer);
            Assert.AreEqual(ExportStatus.Complete, (await export.WriteAsync(false, request, token)).Status);
            DiagnosticMinute capture = await buffer.ReadMinuteAsync(service.Id, now, token);
            if (capture.Batches.Count == 0) capture = await buffer.ReadMinuteAsync(service.Id, now.AddMinutes(1), token);
            DiagnosticBatch packed = Assert.ContainsSingle(capture.Batches);
            ExportTraceServiceRequest decoded = ExportTraceServiceRequest.Parser.ParseFrom(packed.Payload);
            Assert.AreSequenceEqual(request.ResourceSpans.Single().ScopeSpans.ToArray(),
                decoded.ResourceSpans.SelectMany(resource => resource.ScopeSpans).ToArray());
            Assert.AreEqual(3, await db.TraceSpans.CountAsync(token));
            Assert.IsFalse(await db.TraceSpans.AnyAsync(x => x.TraceId == normal.TraceId.ToByteArray(), token));
            Assert.AreEqual(2, await db.TraceSpans.CountAsync(x => x.TraceId == error.TraceId.ToByteArray(), token));
            Span[] delivered = Assert.ContainsSingle(timeline.Deliveries);
            Assert.HasCount(3, delivered);
            Assert.Contains(x => x.TraceId == error.TraceId && TraceEvidence.Failed(x), delivered);
            Assert.IsFalse(await db.IncidentEvidence.AnyAsync(x => x.ServiceId == service.Id, token));

            db.IncidentEvidence.Add(new() { ServiceId = service.Id, Signal = (byte)DiagnosticSignal.Trace,
                Minute = IncidentEvidenceWorker.FloorMinute(now), ReceivedAt = now, Payload = packed.Payload });
            await db.SaveChangesAsync(token);
            ServiceEvidenceReader reader = new(new LegacyLogs([]), factory);
            ServiceEvidencePage<ServiceTraceEvidence> merged = await reader.TracesAsync(service.Id,
                now.AddMinutes(-1), now.AddMinutes(1), 1, token);
            Assert.HasCount(4, merged.Items);
            Assert.HasCount(4, merged.Items.Select(item => item.SpanId).Distinct().ToArray());
            Assert.IsFalse(merged.HasMore);
        }, context.CancellationToken);
    }

    private static async Task<Guid> AddInstanceAsync(ServiceObservabilityDbContext db, Guid sourceId, string name,
        CancellationToken token)
    {
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        InstanceResolution instance = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(),
            tx.GetDbTransaction(), sourceId, "orders", "prod", name, token);
        await tx.CommitAsync(token);
        Assert.IsNotNull(instance.InstanceId);
        return instance.InstanceId.Value;
    }

    private sealed class TraceEvidenceDelivery : ITraceTimelineSink
    {
        public List<Span[]> Deliveries { get; } = [];

        public Task RecordAsync(Guid serviceId, Guid? instanceId, IEnumerable<Span> spans, DbConnection connection,
            DbTransaction transaction, CancellationToken token)
        {
            Deliveries.Add(spans.ToArray());
            return Task.CompletedTask;
        }
    }

    private sealed class LegacyLogs(IReadOnlyList<TelemetryLog> logs) : IApplicationLogHistory
    {
        public Task<TelemetryPage<TelemetryLog, TelemetryContext>> LogsAsync(Guid serviceId, DateTimeOffset from,
            DateTimeOffset to, int page, byte[]? traceId, CancellationToken token, Guid? instanceId = null) =>
            Task.FromResult(new TelemetryPage<TelemetryLog, TelemetryContext>(page == 1
                ? logs.Where(log => (!instanceId.HasValue || instanceId == log.InstanceId) && log.OccurredAt >= from && log.OccurredAt < to &&
                    (traceId is null || log.TraceId == Convert.ToHexStringLower(traceId))).ToArray()
                : [], [], false, false));
    }

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task ExportReusesPendingCursorsAndMinutesAcrossGroupsWithoutMixingInstances() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow.AddMinutes(-3));
            MonitoredService service = await AddServiceAsync(db, minute.AddMinutes(-5), token);
            Guid first = await AddInstanceAsync(db, service.Id, "first", token);
            Guid second = await AddInstanceAsync(db, service.Id, "second", token);
            StabilityMetricWriter writer = new(db);
            foreach ((Guid instance, DateTimeOffset at, int count) in new[]
                { (first, minute, 2), (first, minute, 3), (second, minute, 4), (first, minute.AddMinutes(1), 1) })
            {
                ResourceMetrics resource = ResourceFor("node", at, count);
                ScopeMetrics scope = resource.ScopeMetrics.Single();
                Assert.IsTrue(MetricIngestion.TryPrepare(resource, scope, scope.Metrics.Single(), out MetricIngestion.MetricGroup? group));
                Assert.IsNotNull(group);
                await writer.RecordAsync(service.Id, service.Id, instance, resource, scope, group, minute.AddMinutes(3), new(), token);
            }
            await db.SaveChangesAsync(token);
            Assert.AreEqual(2, await db.StabilityMetricCursors.CountAsync(token));
            StabilityMetric[] rows = await db.StabilityMetrics.AsNoTracking().ToArrayAsync(token);
            Assert.HasCount(3, rows);
            Assert.AreEqual(3L, rows.Single(x => x.InstanceId == first && x.Start == minute).Requests);
            Assert.AreEqual(4L, rows.Single(x => x.InstanceId == second).Requests);
            Assert.AreEqual(1L, rows.Single(x => x.Start == minute.AddMinutes(1)).Requests);
        }, context.CancellationToken);

    [TestMethod]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task SharedDescriptorKeepsSeriesDistinctAndDiagnosticsExcludeRejectedMetrics()
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        return ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync(endpoint!);
            DiagnosticBuffer buffer = new(redis, new());
            Factory factory = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options);
            await using ServiceObservabilityDbContext db = factory.CreateDbContext();
            DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow.AddMinutes(-2));
            MonitoredService service = await AddServiceAsync(db, minute.AddMinutes(-5), token);
            ResourceMetrics resource = ResourceFor("node", minute, 1);
            ScopeMetrics scope = resource.ScopeMetrics.Single();
            Histogram histogram = scope.Metrics.Single().Histogram;
            HistogramDataPoint success = histogram.DataPoints.Single().Clone();
            success.Attributes.Single().Value.IntValue = 200;
            histogram.DataPoints.Add(success);
            ExportMetricsServiceRequest request = new() { ResourceMetrics = { resource } };
            byte[] expected = request.ToByteArray();
            scope.Metrics.Add(new Metric { Name = "invalid", Gauge = new() { DataPoints = { new NumberDataPoint() } } });
            byte[] original = request.ToByteArray();

            MetricExport export = new(factory, new RecordingCandidateObserver(), buffer);
            Assert.AreEqual(ExportStatus.Partial, (await export.WriteAsync(false, request, token)).Status);
            Assert.AreSequenceEqual(original, request.ToByteArray());
            Assert.AreEqual(2, await db.StabilityMetricCursors.CountAsync(token));
            StabilityMetric row = await db.StabilityMetrics.SingleAsync(token);
            Assert.AreEqual(2L, row.Requests);
            Assert.AreEqual(1L, row.Errors);
            DateTimeOffset? received = await buffer.LastReceivedAsync(service.Id, DiagnosticSignal.Metric, token);
            Assert.IsNotNull(received);
            DiagnosticMinute capture = await buffer.ReadMinuteAsync(service.Id, received.Value, token);
            Assert.AreSequenceEqual(expected, capture.Batches.Single().Payload);
        }, context.CancellationToken);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task DiagnosticWritesIsolateServicesPreserveOriginalScoresAndDetectOverflow()
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        await using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync(endpoint);
        DiagnosticBuffer buffer = new(redis, new() { BatchesPerMinute = 64 });
        Guid service = Guid.CreateVersion7();
        Guid other = Guid.CreateVersion7();
        DateTimeOffset minute = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow);
        CancellationToken token = context.CancellationToken;
        List<(Guid ServiceId, DiagnosticBatch Batch)> export = [];
        for (int i = 0; i < 64; i++)
            export.Add((service, new(DiagnosticSignal.Log, Guid.CreateVersion7(), [(byte)i])));
        export.Add((other, new(DiagnosticSignal.Metric, null, [100])));
        export.Add((service, export[0].Batch));
        await buffer.AppendExportAsync(export, minute, null, token);
        await buffer.AppendExportAsync(export, minute.AddSeconds(1), null, token);
        DiagnosticMinute result = await buffer.ReadMinuteAsync(service, minute, token);
        Assert.IsFalse(result.Incomplete);
        Assert.HasCount(64, result.Batches);
        Assert.IsTrue(result.Batches.All(batch => batch.ReceivedAt == minute && batch.Signal == DiagnosticSignal.Log));
        Assert.HasCount(64, result.Batches.Select(batch => batch.InstanceId).Distinct());
        DiagnosticBatch separate = Assert.ContainsSingle((await buffer.ReadMinuteAsync(other, minute, token)).Batches);
        Assert.AreEqual(DiagnosticSignal.Metric, separate.Signal);
        Assert.AreEqual(minute.AddSeconds(1), await buffer.LastReceivedAsync(other, DiagnosticSignal.Metric, token));
        export.Insert(64, (service, new(DiagnosticSignal.Log, Guid.CreateVersion7(), [64])));
        await buffer.AppendExportAsync(export, minute.AddSeconds(2), null, token);
        Assert.IsTrue((await buffer.ReadMinuteAsync(service, minute, token)).Incomplete);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public async Task OversizedDiagnosticSeparatesNeighborsAndKeepsMinuteIncomplete()
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        await using ConnectionMultiplexer redis = await ConnectionMultiplexer.ConnectAsync(endpoint);
        DiagnosticBuffer buffer = new(redis, new());
        Guid service = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        CancellationToken token = context.CancellationToken;
        DiagnosticBatch before = new(DiagnosticSignal.Trace, null, [1]);
        DiagnosticBatch after = new(DiagnosticSignal.Trace, null, [2]);
        ExportTraceServiceRequest request = new() { ResourceSpans = { new ResourceSpans { SchemaUrl = new string('x', 256 * 1024) } } };
        DiagnosticBatch marker = DiagnosticBuffer.Capture(DiagnosticSignal.Trace, null, request);
        await buffer.AppendExportAsync([(service, before), (service, marker), (service, after)], now, null, token);
        DiagnosticMinute minute = await buffer.ReadMinuteAsync(service, now, token);
        Assert.IsTrue(minute.Incomplete);
        Assert.AreSequenceEqual<byte>([1, 2], minute.Batches.Select(batch => batch.Payload.Single()).Order().ToArray());
    }

    [TestMethod]
    public void DiagnosticCapturePreservesExactLimitAndMarksLargerFragments()
    {
        const int limit = 256 * 1024;
        Guid instance = Guid.CreateVersion7();
        // Two length-delimited protobuf fields use four framing bytes each at this size.
        ResourceLogs logs = new() { SchemaUrl = new string('a', limit - 8) };
        ExportLogsServiceRequest request = new() { ResourceLogs = { logs } };
        byte[] expected = request.ToByteArray();
        Assert.HasCount(limit, expected);
        DiagnosticBatch full = DiagnosticBuffer.Capture(DiagnosticSignal.Log, instance, request);
        logs.SchemaUrl += "b";
        DiagnosticBatch marker = DiagnosticBuffer.Capture(DiagnosticSignal.Log, instance, request);
        Assert.AreSequenceEqual(expected, full.Payload);
        Assert.IsEmpty(marker.Payload);
        Assert.AreEqual(instance, marker.InstanceId);
        Assert.AreEqual(DiagnosticSignal.Log, marker.Signal);
    }

    private static ResourceMetrics ResourceFor(string instance, DateTimeOffset minute, int count)
    {
        ResourceMetrics resource = new() { Resource = new() };
        resource.Resource.Attributes.Add([
            new KeyValue { Key = "service.name", Value = new() { StringValue = "orders" } },
            new KeyValue { Key = "deployment.environment.name", Value = new() { StringValue = "prod" } },
            new KeyValue { Key = "service.instance.id", Value = new() { StringValue = instance } }
        ]);
        Histogram histogram = new() { AggregationTemporality = AggregationTemporality.Delta };
        ulong start = (ulong)minute.ToUnixTimeMilliseconds() * 1_000_000;
        for (ulong index = 0; index < (ulong)count; index++)
        {
            HistogramDataPoint point = new() { StartTimeUnixNano = start + index * 100_000_000,
                TimeUnixNano = start + (index + 1) * 100_000_000, Count = 1, Sum = 0.1 };
            point.ExplicitBounds.Add(0.2);
            point.BucketCounts.Add([1UL, 0UL]);
            point.Attributes.Add(new KeyValue { Key = "http.response.status_code", Value = new() { IntValue = 500 } });
            histogram.DataPoints.Add(point);
        }
        resource.ScopeMetrics.Add(new ScopeMetrics { Scope = new() { Name = "test.http" }, Metrics = { new Metric
            { Name = "http.server.request.duration", Unit = "s", Histogram = histogram } } });
        return resource;
    }

    private sealed class Transitions : IHealthTransitionSink
    {
        public List<HealthTransition> Items { get; } = [];

        public Task RecordAsync(HealthTransition transition, DbConnection connection, DbTransaction transaction, CancellationToken token)
        {
            Items.Add(transition);
            return Task.CompletedTask;
        }
    }

    private static async Task<MonitoredService> AddServiceAsync(ServiceObservabilityDbContext db,
        DateTimeOffset start, CancellationToken token, bool self = false)
    {
        MonitoredService service = new(new ServiceCandidate(self, "orders", "prod", "Orders", start), start);
        db.Services.Add(service);
        await db.SaveChangesAsync(token);
        return service;
    }

    private sealed class Factory(DbContextOptions<ServiceObservabilityDbContext> options) : IDbContextFactory<ServiceObservabilityDbContext>
    {
        public ServiceObservabilityDbContext CreateDbContext() => new(options);
    }
}
