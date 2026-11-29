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
            var options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            await using (var db = new ServiceObservabilityDbContext(options)) await db.Database.MigrateAsync(token);
            var factory = new PooledDbContextFactory<ServiceObservabilityDbContext>(options);
            var actor = Guid.CreateVersion7();
            var failed = new SourceAdministration(factory, new FailingAudit());
            await Assert.ThrowsAsync<InvalidOperationException>(() => failed.IssueAsync("source", actor, token));
            await using (var db = new ServiceObservabilityDbContext(options)) Assert.AreEqual(0, await db.Sources.CountAsync(token));
            var admin = new SourceAdministration(factory, new NoopAuditWriter());
            var credentials = new SourceCredentials(factory, TimeProvider.System);
            var issued = await admin.IssueAsync("source", actor, token);
            var old = await credentials.AuthenticateVersionedAsync(issued.Secret, token);
            Assert.IsNotNull(old);
            Assert.IsNull(await credentials.AuthenticateVersionedAsync("vla_" + issued.Secret[4..], token));
            Assert.IsNull(await credentials.AuthenticateVersionedAsync(issued.Secret + "=", token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => failed.RotateAsync(issued.SourceId, old.Version, actor, token));
            Assert.IsNotNull(await credentials.AuthenticateVersionedAsync(issued.Secret, token));
            var rotated = await admin.RotateAsync(issued.SourceId, old.Version, actor, token);
            Assert.AreEqual(SourceRotationStatus.Rotated, rotated.Status);
            var resource = new Resource();
            resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "orders" } });
            resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "production" } });
            var gauge = new Gauge();
            gauge.DataPoints.Add(new NumberDataPoint { TimeUnixNano = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000, AsDouble = 1 });
            var metricScope = new ScopeMetrics();
            metricScope.Metrics.Add(new Metric { Name = "requests", Gauge = gauge });
            var resourceMetrics = new ResourceMetrics { Resource = resource };
            resourceMetrics.ScopeMetrics.Add(metricScope);
            var request = new ExportMetricsServiceRequest();
            request.ResourceMetrics.Add(resourceMetrics);
            var export = new MetricExport(factory, new RecordingCandidateObserver());
            Assert.AreEqual(ExportStatus.Unauthorized, (await export.WriteAsync(issued.SourceId, request, token, old.Version)).Status);
            await using (var db = new ServiceObservabilityDbContext(options)) Assert.AreEqual(0, await db.MetricPoints.CountAsync(token));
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
