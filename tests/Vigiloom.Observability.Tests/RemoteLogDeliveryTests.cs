using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Infrastructure.LogAdmission.Persistence;
using Vigiloom.Infrastructure.LogAdmission;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using OtlpLogRecord = OpenTelemetry.Proto.Logs.V1.LogRecord;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class RemoteLogDeliveryTests(TestContext context)
{
    [TestMethod]
    public Task ExportChecksSourceAndTimesAndPreservesOriginalLog() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            ServiceSource other = new("other", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "orders", "prod", "Orders", now), now.AddMinutes(-1));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Sources.AddRange(source, other);
                db.Services.Add(service);
                await db.SaveChangesAsync(token);
            }
            byte[] trace = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
            byte[] span = Enumerable.Range(1, 8).Select(i => (byte)i).ToArray();
            OtlpLogRecord? log = new()
            { SeverityNumber = SeverityNumber.Error, SeverityText = "ERROR",
                TraceId = ByteString.CopyFrom(trace), SpanId = ByteString.CopyFrom(span), Body = new AnyValue { StringValue = "accepted" } };
            ResourceLogs resource = new() { Resource = new Resource(), SchemaUrl = "https://example.test/resource" };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "orders" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node" } });
            ScopeLogs scope = new() { SchemaUrl = "https://example.test/scope", LogRecords = { log } };
            resource.ScopeLogs.Add(scope);
            ExportLogsServiceRequest request = new() { ResourceLogs = { resource } };
            RecordingDelivery? delivery = new() { Status = LogReceiptStatus.Accepted };
            LogExport export = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), new Fixtures.RecordingCandidateObserver(), delivery);
            Assert.AreEqual(ExportStatus.Partial, (await export.WriteAsync(other.Id, request, token)).Status);
            log.TimeUnixNano = (ulong)now.AddMinutes(-2).ToUnixTimeMilliseconds() * 1_000_000;
            Assert.AreEqual(ExportStatus.Partial, (await export.WriteAsync(source.Id, request, token)).Status);
            log.TimeUnixNano = 0;
            log.ObservedTimeUnixNano = (ulong)now.AddMinutes(-2).ToUnixTimeMilliseconds() * 1_000_000;
            Assert.AreEqual(ExportStatus.Partial, (await export.WriteAsync(source.Id, request, token)).Status);
            log.ObservedTimeUnixNano = (ulong)now.AddHours(1).ToUnixTimeMilliseconds() * 1_000_000;
            Assert.AreEqual(ExportStatus.Partial, (await export.WriteAsync(source.Id, request, token)).Status);
            Assert.AreEqual(0, delivery.Count);
            log.ObservedTimeUnixNano = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000;
            Assert.AreEqual(ExportStatus.Complete, (await export.WriteAsync(source.Id, request, token)).Status);
            ApplicationLogResource sentResource = Assert.ContainsSingle(delivery.Batch!.Resources);
            ApplicationLogScope sentScope = Assert.ContainsSingle(sentResource.Scopes);
            ApplicationLogItem? item = Assert.ContainsSingle(sentScope.Items);
            Assert.AreEqual(service.Id, sentScope.ServiceId);
            Assert.IsNotNull(sentScope.InstanceId);
            Assert.IsTrue(item.UsedObservedTime);
            Assert.IsFalse(item.UsedReceivedTime);
            Assert.AreEqual(DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds()), item.OccurredAt);
            Assert.AreSequenceEqual(trace, item.TraceId);
            Assert.AreSequenceEqual(span, item.SpanId);
            Assert.AreEqual(resource.SchemaUrl, sentResource.ResourceSchemaUrl);
            Assert.AreEqual(scope.SchemaUrl, sentScope.ScopeSchemaUrl);
            OtlpLogRecord parsed = OtlpLogRecord.Parser.ParseFrom(item.RecordPayload);
            Assert.AreEqual("accepted", parsed.Body.StringValue);
            Assert.AreEqual(SeverityNumber.Error, parsed.SeverityNumber);
            Assert.AreEqual("ERROR", parsed.SeverityText);
            Assert.AreEqual(ExportStatus.Complete, (await export.WriteAsync(source.Id, request, token)).Status);
            Assert.AreEqual(2, delivery.Count);
            log.ObservedTimeUnixNano = 0;
            Assert.AreEqual(ExportStatus.Complete, (await export.WriteAsync(source.Id, request, token)).Status);
            item = Assert.ContainsSingle(Assert.ContainsSingle(Assert.ContainsSingle(delivery.Batch!.Resources).Scopes).Items);
            Assert.IsTrue(item.UsedReceivedTime);
            Assert.IsFalse(item.UsedObservedTime);
        }, context.CancellationToken);

    [TestMethod]
    public Task Export_ForwardsOnlyApprovedServicesAndReportsPartialSuccess() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "approved", "prod", "Approved", now), now.AddMinutes(-1));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Sources.Add(source);
                db.Services.Add(service);
                await db.SaveChangesAsync(token);
            }
            static ResourceLogs ResourceFor(string name, string body)
            {
                ResourceLogs resource = new() { Resource = new Resource() };
                resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = name } });
                resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
                resource.ScopeLogs.Add(new ScopeLogs { LogRecords = { new OtlpLogRecord { Body = new AnyValue { StringValue = body } } } });
                return resource;
            }
            ExportLogsServiceRequest request = new() { ResourceLogs = { ResourceFor("approved", "accepted"), ResourceFor("pending", "private") } };
            Fixtures.RecordingCandidateObserver candidates = new();
            RecordingDelivery? delivery = new() { Status = LogReceiptStatus.Accepted };
            LogExport export = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), candidates, delivery);
            ExportResult result = await export.WriteAsync(source.Id, request, token);
            Assert.AreEqual(ExportStatus.Partial, result.Status);
            Assert.AreEqual(1L, result.Rejected);
            Assert.Contains("pending", candidates.Observed);
            ApplicationLogResource resource = Assert.ContainsSingle(delivery.Batch!.Resources);
            ApplicationLogScope scope = Assert.ContainsSingle(resource.Scopes);
            ApplicationLogItem item = Assert.ContainsSingle(scope.Items);
            Assert.AreEqual(service.Id, scope.ServiceId);
            Assert.AreEqual("accepted", OtlpLogRecord.Parser.ParseFrom(item.RecordPayload).Body.StringValue);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Export_ForwardsSharedResourceAndRollsBackOnBusy() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("source", new byte[32], now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Sources.Add(source);
                db.Services.Add(new MonitoredService(new ServiceCandidate(source.Id, "api", "prod", "API", now), now.AddMinutes(-1)));
                await db.SaveChangesAsync(token);
            }
            ResourceLogs resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "api" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node" } });
            resource.ScopeLogs.Add(new ScopeLogs { LogRecords = { new OtlpLogRecord() } });
            resource.ScopeLogs.Add(new ScopeLogs { LogRecords = { new OtlpLogRecord() } });
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            RecordingDelivery? delivery = new();
            LogExport export = new(factory, new ApprovedCandidates(), delivery);
            ExportLogsServiceRequest request = new() { ResourceLogs = { resource } };
            Assert.AreEqual(ExportStatus.Retry, (await export.WriteAsync(source.Id, request, token)).Status);
            await using (ServiceObservabilityDbContext db = new(options)) Assert.AreEqual(0, await db.Instances.CountAsync(token));
            delivery.Status = LogReceiptStatus.Accepted;
            Assert.AreEqual(ExportStatus.Complete, (await export.WriteAsync(source.Id, request, token)).Status);
            Assert.HasCount(1, delivery.Batch!.Resources);
            Assert.HasCount(2, delivery.Batch.Resources[0].Scopes);
            await using ServiceObservabilityDbContext verify = new(options);
            Assert.AreEqual(1, await verify.Instances.CountAsync(token));
            Assert.AreEqual(0, await verify.LogRecords.CountAsync(token));
        }, context.CancellationToken);

    private sealed class RecordingDelivery : IApplicationLogDelivery
    {
        public LogReceiptStatus Status { get; set; } = LogReceiptStatus.Busy;
        public ApplicationLogBatch? Batch { get; private set; }
        public int Count { get; private set; }
        public Task<LogReceipt> SendSourcesAsync(ApplicationLogBatch[] batches, CancellationToken token)
        {
            Count++;
            return Task.FromResult(new LogReceipt(Status));
        }
        public Task<LogReceipt> SendAsync(ApplicationLogBatch batch, CancellationToken token)
        {
            Count++;
            Batch = batch;
            return Task.FromResult(new LogReceipt(Status));
        }
    }
    private sealed class ApprovedCandidates : ICandidateObserver
    {
        public Task<CandidateObservation> ObserveAsync(AuthenticatedSource source, string serviceKey, string environment, string displayName, CancellationToken token, string? serviceNamespace = null) => Task.FromResult(CandidateObservation.AlreadyApproved);
        public Task<CandidateObservation> ObserveAsync(Guid sourceId, string serviceKey, string environment, string displayName, CancellationToken token, string? serviceNamespace = null) => Task.FromResult(CandidateObservation.AlreadyApproved);
    }
}
