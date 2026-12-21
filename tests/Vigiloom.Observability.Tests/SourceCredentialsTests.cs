using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Data.SqlClient;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Tests.Fixtures;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class SourceCredentialsTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task ConcurrentCandidateReadsKeepTheCredentialVersionLocked() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            await using (ServiceObservabilityDbContext db = new(options)) await db.Database.MigrateAsync(token);
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            Guid actor = Guid.CreateVersion7();
            SourceAdministration admin = new(factory, new NoopAuditWriter());
            ReportKey issued = await CreateReportKeyAsync(admin, "shared collector", actor, token);
            AuthenticatedSource? current = await new SourceCredentials(factory, TimeProvider.System).AuthenticateVersionedAsync(issued.Secret, token);
            Assert.IsNotNull(current);
            using GatedResources handler = new();
            using HttpClient client = new(handler) { BaseAddress = new Uri("http://resources") };
            RemoteCandidateObserver observer = new(client, factory);
            Task<CandidateObservation>[] reads =
            [
                observer.ObserveAsync(current, "orders", "prod", "orders", token),
                observer.ObserveAsync(current, "catalog", "prod", "catalog", token)
            ];
            CandidateObservation[] completed;
            try
            {
                await handler.ConcurrentRequests.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                await using ServiceObservabilityDbContext write = await factory.CreateDbContextAsync(token);
                await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await write.Database.BeginTransactionAsync(token);
                await write.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 0", token);
                SqlException blocked = await Assert.ThrowsAsync<SqlException>(() => write.Database.ExecuteSqlAsync($"""
                    UPDATE [service].[Sources] SET [RevokedAt] = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') WHERE [Id] = {issued.SourceId}
                    """, token));
                Assert.AreEqual(1222, blocked.Number);
                await transaction.RollbackAsync(token);
            }
            finally
            {
                handler.Release.TrySetResult();
                completed = await Task.WhenAll(reads);
            }
            Assert.AreSequenceEqual(new[] { CandidateObservation.AlreadyApproved, CandidateObservation.AlreadyApproved }, completed);
            Assert.IsTrue(await admin.RevokeAsync(issued.SourceId, actor, token));
            Assert.AreEqual(CandidateObservation.SourceUnavailable, await observer.ObserveAsync(current, "orders", "prod", "orders", token));
            Assert.AreEqual(2, handler.RequestCount);
        }, context.CancellationToken);

    [TestMethod]
    public Task OnlyAnActiveBindingWithTheCurrentCredentialCanSkipRemoteDiscovery() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            await using ServiceObservabilityDbContext db = await factory.CreateDbContextAsync(token);
            await db.Database.MigrateAsync(token);
            Guid actor = Guid.CreateVersion7();
            SourceAdministration admin = new(factory, new NoopAuditWriter());
            ReportKey issue = await CreateReportKeyAsync(admin, "collector", actor, token);
            AuthenticatedSource? credential = await new SourceCredentials(factory, TimeProvider.System).AuthenticateVersionedAsync(issue.Secret, token);
            Assert.IsNotNull(credential);

            MonitoredService service = MonitoredService.FromResource(Guid.CreateVersion7(), issue.SourceId,
                "orders", "prod", "Orders", DateTimeOffset.UtcNow, "namespace-a");
            db.Services.Add(service);
            await db.SaveChangesAsync(token);

            using UnavailableResources handler = new();
            using HttpClient client = new(handler) { BaseAddress = new Uri("http://resources") };
            RemoteCandidateObserver observer = new(client, factory);
            Assert.AreEqual(CandidateObservation.AlreadyApproved,
                await observer.ObserveAsync(credential, "orders", "prod", "Orders", token, "namespace-a"));
            Assert.AreEqual(0, handler.RequestCount);
            Assert.AreEqual(CandidateObservation.Busy,
                await observer.ObserveAsync(credential, "orders", "prod", "Orders", token, "Namespace-a"));
            Assert.AreEqual(1, handler.RequestCount);
            Assert.AreEqual(CandidateObservation.Busy,
                await observer.ObserveAsync(credential, "orders", "prod", "", token, "namespace-a"));
            Assert.AreEqual(2, handler.RequestCount);

            service.Revoke(DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
            Assert.AreEqual(CandidateObservation.Busy,
                await observer.ObserveAsync(credential, "orders", "prod", "Orders", token, "namespace-a"));
            Assert.AreEqual(3, handler.RequestCount);

            service.Resume(DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
            SourceRotationResult rotation = await admin.RotateAsync(issue.SourceId, credential.Version, actor, token);
            Assert.AreEqual(SourceRotationStatus.Rotated, rotation.Status);
            Assert.AreEqual(CandidateObservation.SourceUnavailable,
                await observer.ObserveAsync(credential, "orders", "prod", "Orders", token, "namespace-a"));
            Assert.AreEqual(3, handler.RequestCount);
        }, context.CancellationToken);

    [TestMethod]
    public Task IssueRotateAndRevokeSources() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            await using (ServiceObservabilityDbContext db = new(options)) await db.Database.MigrateAsync(token);
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            Guid actor = Guid.CreateVersion7();
            SourceAdministration failed = new(factory, new FailingAudit());
            await Assert.ThrowsAsync<InvalidOperationException>(() => failed.CreateAsync("source", actor, token));
            await using (ServiceObservabilityDbContext db = new(options)) Assert.AreEqual(0, await db.Sources.CountAsync(token));
            SourceAdministration admin = new(factory, new NoopAuditWriter());
            SourceCredentials credentials = new(factory, TimeProvider.System);
            ReportKey issued = await CreateReportKeyAsync(admin, "source", actor, token);
            AuthenticatedSource? old = await credentials.AuthenticateVersionedAsync(issued.Secret, token);
            Assert.IsNotNull(old);
            Assert.IsNull(await credentials.AuthenticateVersionedAsync("vla_" + issued.Secret[4..], token));
            Assert.IsNull(await credentials.AuthenticateVersionedAsync(issued.Secret + "=", token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => failed.RotateAsync(issued.SourceId, old.Version, actor, token));
            Assert.IsNotNull(await credentials.AuthenticateVersionedAsync(issued.Secret, token));
            SourceRotationResult rotated = await admin.RotateAsync(issued.SourceId, old.Version, actor, token);
            Assert.AreEqual(SourceRotationStatus.Rotated, rotated.Status);
            Resource resource = new();
            resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "orders" } });
            resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "production" } });
            Gauge gauge = new();
            gauge.DataPoints.Add(new NumberDataPoint { TimeUnixNano = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000, AsDouble = 1 });
            ScopeMetrics metricScope = new();
            metricScope.Metrics.Add(new Metric { Name = "requests", Gauge = gauge });
            ResourceMetrics resourceMetrics = new() { Resource = resource };
            resourceMetrics.ScopeMetrics.Add(metricScope);
            ExportMetricsServiceRequest request = new();
            request.ResourceMetrics.Add(resourceMetrics);
            MetricExport export = new(factory, new RecordingCandidateObserver());
            Assert.AreEqual(ExportStatus.Unauthorized, (await export.WriteAsync(issued.SourceId, request, token, old.Version)).Status);
            await using (ServiceObservabilityDbContext db = new(options)) Assert.AreEqual(0, await db.MetricPoints.CountAsync(token));
            Assert.IsNull(await credentials.AuthenticateVersionedAsync(issued.Secret, token));
            Assert.IsNotNull(await credentials.AuthenticateVersionedAsync(rotated.Credential, token));
            Assert.AreEqual(SourceRotationStatus.Conflict, (await admin.RotateAsync(issued.SourceId, old.Version, actor, token)).Status);
            await Assert.ThrowsAsync<InvalidOperationException>(() => failed.RevokeAsync(issued.SourceId, actor, token));
            Assert.IsNotNull(await credentials.AuthenticateVersionedAsync(rotated.Credential, token));
            Assert.IsTrue(await admin.RevokeAsync(issued.SourceId, actor, token));
            Assert.IsNull(await credentials.AuthenticateVersionedAsync(rotated.Credential, token));
        }, context.CancellationToken);

    private sealed record ReportKey(Guid SourceId, string Secret);

    private static async Task<ReportKey> CreateReportKeyAsync(SourceAdministration admin, string name, Guid actor, CancellationToken token)
    {
        SourceCreated source = await admin.CreateAsync(name, actor, token);
        ServiceSourceSummary row = (await admin.ListAsync(1, token)).Single(x => x.Id == source.SourceId);
        SourceRotationResult key = await admin.RotateAsync(source.SourceId, Convert.FromBase64String(row.Version), actor, token);
        return new(source.SourceId, key.Credential!);
    }

    private sealed class FailingAudit : IOperationAuditWriter<OperationAudit>
    {
        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken token) =>
            throw new InvalidOperationException("Injected audit failure.");
    }

    private sealed class GatedResources : HttpMessageHandler
    {
        private int requestCount;
        internal int RequestCount => Volatile.Read(ref requestCount);
        internal TaskCompletionSource ConcurrentRequests { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Interlocked.Increment(ref requestCount) == 2) ConcurrentRequests.TrySetResult();
            await Release.Task.WaitAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(ApplicationObservationStatus.AlreadyApproved) };
        }
    }

    private sealed class UnavailableResources : HttpMessageHandler
    {
        internal int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }
}
