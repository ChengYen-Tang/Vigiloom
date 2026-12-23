using Google.Protobuf;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class TraceIngestionTests(TestContext context)
{
    [TestMethod]
    public Task TraceContextLookupDoesNotWaitForAnotherService() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService other = new(new ServiceCandidate(false, "other", "prod", "Other", now), now);
            MonitoredService service = new(new ServiceCandidate(false, "api", "prod", "API", now), now);
            await using ServiceObservabilityDbContext blocker = new(options);
            await blocker.Database.MigrateAsync(token);

            blocker.Services.AddRange(other, service);
            TraceContext unrelated = new() { ServiceId = other.Id, ResourcePayload = [], ScopePayload = [],
                ResourceSchemaUrl = "", ScopeSchemaUrl = "", ContentHash = new byte[32] };
            blocker.TraceContexts.Add(unrelated);
            await blocker.SaveChangesAsync(token);

            await using IDbContextTransaction held = await blocker.Database.BeginTransactionAsync(token);
            await blocker.Database.ExecuteSqlAsync($"""
                SELECT [RowId] FROM [service].[TraceContexts] WITH (XLOCK, ROWLOCK, INDEX(PK_TraceContexts)) WHERE [RowId] = {unrelated.RowId}
                """, token);
            await using ServiceObservabilityDbContext writer = new(options);
            await using IDbContextTransaction write = await writer.Database.BeginTransactionAsync(token);
            await writer.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 1500", token);
            TraceWriteGroup group = new(new ResourceSpans { Resource = new Resource() }, new ScopeSpans(),
                new(InstanceResolutionStatus.Unidentified, new(service.Id, now, service.MetricSeriesScope), null));
            TraceContext resolved = Assert.ContainsSingle(await TraceIngestion.ResolveContextsAsync(writer, [group], token));
            Assert.AreEqual(service.Id, resolved.ServiceId);
            await writer.SaveChangesAsync(token);
            await write.CommitAsync(token);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task TraceExport_AcceptsLargeBatchAcrossInstancesAndWritesTimeline() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = new(new ServiceCandidate(false, "api", "prod", "API", now), now.AddMinutes(-1));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            DbContextOptions<SchedulingDbContext> scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(scheduling)) await db.Database.MigrateAsync(token);
            ResourceSpans resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "api" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node" } });
            ulong nanos = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000;
            foreach (int count in new[] { 960, 60 })
            {
                ScopeSpans scope = new();
                for (int i = 0; i < count; i++) scope.Spans.Add(new Span { TraceId = ByteString.CopyFrom(Enumerable.Repeat((byte)1, 16).ToArray()),
                    SpanId = ByteString.CopyFrom(Enumerable.Repeat((byte)2, 8).ToArray()), StartTimeUnixNano = nanos, EndTimeUnixNano = nanos });
                resource.ScopeSpans.Add(scope);
            }
            ResourceSpans otherResource = new() { Resource = resource.Resource.Clone() };
            otherResource.Resource.Attributes.Single(attribute => attribute.Key == "service.instance.id").Value.StringValue = "Node";
            ScopeSpans otherScope = new();
            Span sample = resource.ScopeSpans[0].Spans[0].Clone();
            sample.ParentSpanId = ByteString.CopyFrom(Enumerable.Repeat((byte)3, 8).ToArray());
            for (int i = 0; i < 80; i++) otherScope.Spans.Add(sample.Clone());
            otherResource.ScopeSpans.Add(otherScope);
            resource.ScopeSpans[0].Spans[0].Status = new Status { Code = Status.Types.StatusCode.Error };
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            await using RabbitConnection rabbit = new(new ConfigurationBuilder().Build());
            await using RabbitEventPublisher publisher = new(rabbit, new EventTopology("trace-test", []));
            TraceExport export = new(factory, new Fixtures.RecordingCandidateObserver(),
                new TraceTimelineSink(new OutboxWriter([new EventOutboxHandler(publisher)])));
            ExportTraceServiceRequest request = new() { ResourceSpans = { resource, otherResource } };
            Assert.AreEqual(ExportStatus.Complete, (await export.WriteAsync(false, request, token)).Status);
            await using ServiceObservabilityDbContext check = new(options);
            Assert.AreEqual(1100, await check.TraceSpans.CountAsync(token));
            Assert.AreEqual(2, await check.Instances.CountAsync(token));
            Assert.AreEqual(2, await check.TraceContexts.CountAsync(token));
            Guid first = await check.Instances.Where(instance => instance.ExternalInstanceIdBytes == System.Text.Encoding.Unicode.GetBytes("node"))
                .Select(instance => instance.Id).SingleAsync(token);
            TelemetryHistory history = new(factory);
            Assert.IsTrue((await history.TracesAsync(service.Id, now.AddMinutes(-1), now.AddMinutes(1), 1,
                sample.TraceId.ToByteArray(), token, first)).Items is { Count: 25 } filtered && filtered.All(span => span.InstanceId == first));
            Assert.AreEqual(1020, await check.TraceSpans.CountAsync(span => span.InstanceId == first && span.ParentSpanId == null, token));
            Assert.AreEqual(80, await check.TraceSpans.CountAsync(span => span.InstanceId != first && span.ParentSpanId == sample.ParentSpanId.ToByteArray(), token));
            Assert.AreEqual(1, await check.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS [Value] FROM [scheduling].[Outbox]").SingleAsync(token));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task TraceIngestion_RequiresApprovalAndRollsBackOnWriteFailure() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = new(new ServiceCandidate(false, "api", "prod", "API", now), now.AddMinutes(-1));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.MigrateAsync(token);
                db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            ResourceSpans resource = new() { Resource = new Resource(), SchemaUrl = "resource-schema" };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "api" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.instance.id", Value = new AnyValue { StringValue = "node" } });
            ScopeSpans scope = new() { SchemaUrl = "scope-schema" };
            Span? span = new()
            { Name = "operation", TraceId = ByteString.CopyFrom(Enumerable.Range(1, 16).Select(i => (byte)i).ToArray()),
                SpanId = ByteString.CopyFrom(Enumerable.Range(1, 8).Select(i => (byte)i).ToArray()),
                StartTimeUnixNano = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000,
                EndTimeUnixNano = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000 };
            scope.Spans.Add(span);
            TraceIngestion ingestion = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            Assert.AreEqual(TraceIngestionStatus.Unauthorized, await ingestion.WriteAsync(Guid.CreateVersion7(), resource, scope, token));
            span.TraceId = ByteString.CopyFrom(new byte[16]);
            Assert.AreEqual(TraceIngestionStatus.Invalid, await ingestion.WriteAsync(service.Id, resource, scope, token));
            span.TraceId = ByteString.CopyFrom(Enumerable.Range(1, 16).Select(i => (byte)i).ToArray());
            span.StartTimeUnixNano = (ulong)now.AddMinutes(-2).ToUnixTimeMilliseconds() * 1_000_000;
            Assert.AreEqual(TraceIngestionStatus.BeforeApproval, await ingestion.WriteAsync(service.Id, resource, scope, token));
            span.StartTimeUnixNano = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000;
            span.EndTimeUnixNano = (ulong)now.AddHours(1).ToUnixTimeMilliseconds() * 1_000_000;
            Assert.AreEqual(TraceIngestionStatus.FutureTimestamp, await ingestion.WriteAsync(service.Id, resource, scope, token));
            span.EndTimeUnixNano = span.StartTimeUnixNano;
            await using (ServiceObservabilityDbContext db = new(options))
            {
                Assert.AreEqual(0, await db.TraceSpans.CountAsync(token));
                Assert.AreEqual(0, await db.Instances.CountAsync(token));
                await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER [service].[FailSpanInsert] ON [service].[TraceSpans] INSTEAD OF INSERT AS THROW 51004, 'test failure', 1", token);
            }
            await Assert.ThrowsAsync<DbUpdateException>(() => ingestion.WriteAsync(service.Id, resource, scope, token));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                Assert.AreEqual(0, await db.TraceSpans.CountAsync(token));
                Assert.AreEqual(0, await db.TraceContexts.CountAsync(token));
                Assert.AreEqual(0, await db.Instances.CountAsync(token));
                await db.Database.ExecuteSqlRawAsync("DROP TRIGGER [service].[FailSpanInsert]", token);
            }
            Assert.AreEqual(TraceIngestionStatus.Accepted, await ingestion.WriteAsync(service.Id, resource, scope, token));
            await using ServiceObservabilityDbContext check = new(options);
            Domain.Telemetry.TraceSpan saved = await check.TraceSpans.Include(x => x.Context).SingleAsync(token);
            Assert.AreEqual(service.Id, saved.ServiceId);
            Assert.IsNotNull(saved.InstanceId);
            Assert.AreSequenceEqual(span.TraceId.ToByteArray(), saved.TraceId);
            Assert.AreEqual("operation", Span.Parser.ParseFrom(saved.SpanPayload).Name);
            Assert.AreEqual("scope-schema", saved.Context.ScopeSchemaUrl);
            Assert.AreEqual(TraceIngestionStatus.Accepted, await ingestion.WriteAsync(service.Id, resource, scope, token));
            Assert.AreEqual(2, await check.TraceSpans.CountAsync(token));
            Assert.AreEqual(1, await check.TraceContexts.CountAsync(token));
            TraceIngestionStatus[] concurrent = await Task.WhenAll(
                ingestion.WriteAsync(service.Id, resource, scope, token),
                ingestion.WriteAsync(service.Id, resource, scope, token));
            Assert.IsTrue(concurrent.All(result => result == TraceIngestionStatus.Accepted));
            Assert.AreEqual(4, await check.TraceSpans.CountAsync(token));
            Assert.AreEqual(1, await check.TraceContexts.CountAsync(token));
        }, context.CancellationToken);
}
