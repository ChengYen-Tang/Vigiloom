using System.Data.Common;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Telemetry;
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
    public Task IssueRotateAndRevokeSources() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            await using (ServiceObservabilityDbContext db = new(options)) await db.Database.MigrateAsync(token);
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            Guid actor = Guid.CreateVersion7();
            SourceAdministration failed = new(factory, new FailingAudit());
            await Assert.ThrowsAsync<InvalidOperationException>(() => failed.IssueAsync("source", actor, token));
            await using (ServiceObservabilityDbContext db = new(options)) Assert.AreEqual(0, await db.Sources.CountAsync(token));
            SourceAdministration admin = new(factory, new NoopAuditWriter());
            SourceCredentials credentials = new(factory, TimeProvider.System);
            SourceCredentialIssue issued = await admin.IssueAsync("source", actor, token);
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

    private sealed class FailingAudit : IOperationAuditWriter<OperationAudit>
    {
        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken token) =>
            throw new InvalidOperationException("Injected audit failure.");
    }
}
