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
    public Task Export_ForwardsOnlyApprovedServicesAndReportsPartialSuccess() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            var now = DateTimeOffset.UtcNow;
            var source = new ServiceSource("source", new byte[32], now);
            var service = new MonitoredService(new ServiceCandidate(source.Id, "approved", "prod", "Approved", now), now.AddMinutes(-1));
            await using (var db = new ServiceObservabilityDbContext(options))
            {
                await db.Database.MigrateAsync(token);
                db.Sources.Add(source);
                db.Services.Add(service);
                await db.SaveChangesAsync(token);
            }
            static ResourceLogs ResourceFor(string name, string body)
            {
                var resource = new ResourceLogs { Resource = new Resource() };
                resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = name } });
                resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
                resource.ScopeLogs.Add(new ScopeLogs { LogRecords = { new OtlpLogRecord { Body = new AnyValue { StringValue = body } } } });
                return resource;
            }
            var request = new ExportLogsServiceRequest { ResourceLogs = { ResourceFor("approved", "accepted"), ResourceFor("pending", "private") } };
            var candidates = new Fixtures.RecordingCandidateObserver();
            var delivery = new RecordingDelivery { Status = LogReceiptStatus.Accepted };
            var export = new LogExport(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), candidates, delivery);
            var result = await export.WriteAsync(source.Id, request, token);
            Assert.AreEqual(ExportStatus.Partial, result.Status);
            Assert.AreEqual(1L, result.Rejected);
            Assert.Contains("pending", candidates.Observed);
            var resource = Assert.ContainsSingle(delivery.Batch!.Resources);
            var scope = Assert.ContainsSingle(resource.Scopes);
            var item = Assert.ContainsSingle(scope.Items);
            Assert.AreEqual(service.Id, scope.ServiceId);
            Assert.AreEqual("accepted", OtlpLogRecord.Parser.ParseFrom(item.RecordPayload).Body.StringValue);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Export_ForwardsSharedResourceAndRollsBackOnBusy() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            var options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            var now = DateTimeOffset.UtcNow;
            var source = new ServiceSource("source", new byte[32], now);
            await using (var db = new ServiceObservabilityDbContext(options))
            {
                await db.Database.MigrateAsync(token);
                db.Sources.Add(source);
                db.Services.Add(new MonitoredService(new ServiceCandidate(source.Id, "api", "prod", "API", now), now.AddMinutes(-1)));
                await db.SaveChangesAsync(token);
            }
            var resource = new ResourceLogs { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "api" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node" } });
            resource.ScopeLogs.Add(new ScopeLogs { LogRecords = { new OtlpLogRecord() } });
            resource.ScopeLogs.Add(new ScopeLogs { LogRecords = { new OtlpLogRecord() } });
            var factory = new PooledDbContextFactory<ServiceObservabilityDbContext>(options);
            var delivery = new RecordingDelivery();
            var export = new LogExport(factory, new ApprovedCandidates(), delivery);
            var request = new ExportLogsServiceRequest { ResourceLogs = { resource } };
            Assert.AreEqual(ExportStatus.Retry, (await export.WriteAsync(source.Id, request, token)).Status);
            await using (var db = new ServiceObservabilityDbContext(options)) Assert.AreEqual(0, await db.Instances.CountAsync(token));
            delivery.Status = LogReceiptStatus.Accepted;
            Assert.AreEqual(ExportStatus.Complete, (await export.WriteAsync(source.Id, request, token)).Status);
            Assert.HasCount(1, delivery.Batch!.Resources);
            Assert.HasCount(2, delivery.Batch.Resources[0].Scopes);
            await using var verify = new ServiceObservabilityDbContext(options);
            Assert.AreEqual(1, await verify.Instances.CountAsync(token));
            Assert.AreEqual(0, await verify.LogRecords.CountAsync(token));
        }, context.CancellationToken);

    private sealed class RecordingDelivery : IApplicationLogDelivery
    {
        public LogReceiptStatus Status { get; set; } = LogReceiptStatus.Busy;
        public ApplicationLogBatch? Batch { get; private set; }
        public Task<LogReceipt> SendAsync(ApplicationLogBatch batch, CancellationToken token)
        {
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
