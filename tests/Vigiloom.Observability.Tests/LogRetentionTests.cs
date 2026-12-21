using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using StackExchange.Redis;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Stability;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Tests.Fixtures;
using Vigiloom.Operations.Application.Timeline;
using Vigiloom.Operations.ApplicationLogs;
using Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;
using History = Vigiloom.Operations.ApplicationLogs.ApplicationLogHistory;

namespace Vigiloom.Observability.Tests;

[TestClass]
public sealed class LogRetentionTests(TestContext context)
{
    [TestMethod]
    public void Split_SeverityAndExceptionSignals_KeepOnlyRoutineLogsInTheBuffer()
    {
        ScopeLogs scope = new()
        {
            LogRecords =
            {
                new LogRecord { SeverityNumber = SeverityNumber.Warn },
                new LogRecord { SeverityText = "critical" },
                new LogRecord { SeverityNumber = SeverityNumber.Fatal4 },
                new LogRecord { SeverityText = "Error" },
                new LogRecord { EventName = "exception" },
                new LogRecord { SeverityNumber = SeverityNumber.Warn, Attributes = { Field("ExceptionType", "SqlException") } },
                new LogRecord { SeverityNumber = SeverityNumber.Warn, Attributes = { Field("ErrorType", "TimeoutException") } },
                new LogRecord { SeverityNumber = SeverityNumber.Debug, Attributes = { Field("exception.stacktrace", "stack") } }
            }
        };
        (IReadOnlyList<ApplicationLogItem> stored, ScopeLogs? recent) = LogRetention.Split(scope, DateTimeOffset.UtcNow, true);
        Assert.HasCount(7, stored);
        Assert.IsNotNull(recent);
        Assert.AreEqual(SeverityNumber.Warn, Assert.ContainsSingle(recent.LogRecords).SeverityNumber);
        Assert.HasCount(8, LogRetention.Split(scope, DateTimeOffset.UtcNow, false).Stored);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    [TestCategory("Integration")]
    [TestCategory("Database")]
    public Task Export_HealthyService_PersistsExceptionsAndBuffersOnlyRoutineRecords(bool self)
    {
        string? endpoint = Environment.GetEnvironmentVariable("VIGILOOM_TEST_GARNET");
        if (string.IsNullOrWhiteSpace(endpoint)) Assert.Inconclusive("Set VIGILOOM_TEST_GARNET to an isolated Garnet endpoint.");
        return SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await using ConnectionMultiplexer connection = await ConnectionMultiplexer.ConnectAsync(endpoint);
            DiagnosticBuffer buffer = new(connection, new());
            PooledDbContextFactory<ServiceObservabilityDbContext> services = new(new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options);
            PooledDbContextFactory<CentralLogsDbContext> logs = new(new DbContextOptionsBuilder<CentralLogsDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory_CentralLogs", "logs")).Options);
            await using (CentralLogsDbContext db = await logs.CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            await using (LogAdmissionDbContext db = new(new DbContextOptionsBuilder<LogAdmissionDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "logquota")).Options))
                await db.Database.MigrateAsync(token);
            await using (OperationsDbContext db = new(new DbContextOptionsBuilder<OperationsDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options))
                await db.Database.MigrateAsync(token);
            DateTimeOffset start = IncidentEvidenceWorker.FloorMinute(DateTimeOffset.UtcNow).AddMinutes(-2);
            ServiceSource source = self ? ServiceSource.CreateSelf(start) : new("external", new byte[32], start);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", start), start);
            await using (ServiceObservabilityDbContext db = await services.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                db.AddRange(source, service);
                await db.SaveChangesAsync(token);
            }
            Delivery delivery = new(new(logs, new TimelineWriter()), new(logs));
            TelemetryExports export = new(services, new RecordingCandidateObserver(), delivery) { Diagnostics = buffer };
            LogRecord latest = new()
            {
                SeverityNumber = SeverityNumber.Info, Body = new() { StringValue = "order failed" },
                Attributes = { Field("exception.type", "OrderException"), Field("exception.stacktrace", "at Checkout()") },
                TraceId = ByteString.CopyFrom(Enumerable.Repeat((byte)1, 16).ToArray()),
                SpanId = ByteString.CopyFrom(Enumerable.Repeat((byte)2, 8).ToArray()),
                TimeUnixNano = (ulong)start.AddSeconds(15).ToUnixTimeSeconds() * 1_000_000_000
            };
            LogRecord earlier = latest.Clone();
            earlier.TimeUnixNano -= 1_000_000_000;
            LogRecord other = latest.Clone();
            other.TraceId = ByteString.CopyFrom(Enumerable.Repeat((byte)3, 16).ToArray());
            ScopeLogs scope = new() { LogRecords = { latest, earlier, other,
                new LogRecord { SeverityNumber = SeverityNumber.Error }, new LogRecord { SeverityNumber = SeverityNumber.Warn } } };
            ResourceLogs resource = new() { Resource = new Resource { Attributes = { Field("service.name", "orders"),
                Field("deployment.environment.name", "prod"), Field("service.instance.id", "node") } }, ScopeLogs = { scope } };
            ExportResult result = await export.LogsAsync(new(source.Id, source.Version), new() { ResourceLogs = { resource } }, token);
            Assert.AreEqual(ExportStatus.Complete, result.Status);
            Assert.AreEqual(2, delivery.Additional);
            Assert.HasCount(2, latest.Attributes);
            DateTimeOffset? received = await buffer.LastReceivedAsync(service.Id, DiagnosticSignal.Log, token);
            Assert.IsNotNull(received);
            DiagnosticMinute minute = await buffer.ReadMinuteAsync(service.Id, received.Value, token);
            LogRecord buffered = Assert.ContainsSingle(LogIngestion.ReadBatch(Assert.ContainsSingle(minute.Batches).Payload));
            Assert.AreEqual(SeverityNumber.Warn, buffered.SeverityNumber);

            ServiceEvidenceReader reader = new(delivery, services);
            DateTimeOffset end = DateTimeOffset.UtcNow.AddMinutes(1);
            ServiceEvidencePage<ServiceLogEvidence> all = await reader.LogsAsync(service.Id, start, end, 1, null, token);
            Assert.HasCount(3, all.Items);
            Assert.Contains("Error", all.Items.Select(item => item.Severity));
            string trace = Convert.ToHexStringLower(latest.TraceId.Span);
            ServiceLogEvidence evidence = Assert.ContainsSingle((await reader.LogsAsync(service.Id, start, end, 1, trace, token)).Items);
            Assert.AreEqual(start.AddSeconds(15), evidence.OccurredAt);
            Assert.AreEqual(Convert.ToHexStringLower(latest.SpanId.Span), evidence.SpanId);
            Assert.Contains("OrderException", evidence.Body);
            Assert.Contains("at Checkout()", evidence.Body);
            Assert.Contains("vigiloom.exception.count = 2", evidence.Body);
            Assert.Contains(start.AddSeconds(14).ToString("O"), evidence.Body);
        }, context.CancellationToken);
    }

    private static KeyValue Field(string key, string value) => new() { Key = key, Value = new() { StringValue = value } };

    private sealed class Delivery(ApplicationLogIngestion ingestion, History history) : IApplicationLogDelivery, IApplicationLogHistory
    {
        public Task<LogReceipt> SendSourcesAsync(ApplicationLogBatch[] batches, CancellationToken token) =>
            ingestion.ReceiveSourcesAsync(batches, token);

        internal int Additional { get; private set; }
        public Task<LogReceipt> SendAsync(ApplicationLogBatch batch, CancellationToken token)
        {
            Additional = batch.AdditionalRecordCount;
            return ingestion.ReceiveGroupedAsync(batch, token);
        }

        public Task<TelemetryPage<TelemetryLog, TelemetryContext>> LogsAsync(Guid serviceId, DateTimeOffset from,
            DateTimeOffset to, int page, byte[]? traceId, CancellationToken token, Guid? instanceId = null) =>
            history.GetAsync(serviceId, from, to, page, traceId is null ? null : Convert.ToHexStringLower(traceId), token, instanceId);
    }
}
