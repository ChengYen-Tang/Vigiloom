using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application.Telemetry.Retention;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class MetricWriteFenceTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task UnidentifiedMetricWaitsForServiceFenceAndCanRetryAfterRelease() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource source = new("monitor", new byte[32], now);
            MonitoredService service = new(new ServiceCandidate(source.Id, "test", "prod", "Test", now), now.AddMinutes(-1));
            await using (ServiceObservabilityDbContext setup = new(options))
            {
                await setup.Database.MigrateAsync(token);
                setup.Sources.Add(source);
                setup.Services.Add(service);
                await setup.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            ResourceMetrics resource = new() { Resource = new Resource() };
            resource.Resource.Attributes.Add(new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "test" } });
            resource.Resource.Attributes.Add(new KeyValue { Key = "deployment.environment.name", Value = new AnyValue { StringValue = "prod" } });
            Metric metric = new()
            { Name = "value", Gauge = new Gauge { DataPoints = { new NumberDataPoint
            {
                TimeUnixNano = (ulong)now.ToUnixTimeMilliseconds() * 1_000_000, AsInt = 42
            } } } };
            MetricIngestion ingestion = new(factory);
            await using (ServiceObservabilityDbContext blocker = await factory.CreateDbContextAsync(token))
            await using (IDbContextTransaction transaction = await blocker.Database.BeginTransactionAsync(token))
            {
                Assert.IsTrue(await ServiceInstanceResolver.LockServiceAsync(blocker.Database.GetDbConnection(),
                    transaction.GetDbTransaction(), service.Id, token));
                Assert.AreEqual(MetricIngestionStatus.Busy, await ingestion.WriteAsync(source.Id, resource, new ScopeMetrics(), metric, token));
                await using ServiceObservabilityDbContext check = await factory.CreateDbContextAsync(token);
                Assert.AreEqual(0, await check.MetricPoints.CountAsync(token));
                await transaction.CommitAsync(token);
            }
            Assert.AreEqual(MetricIngestionStatus.Accepted, await ingestion.WriteAsync(source.Id, resource, new ScopeMetrics(), metric, token));
            MetricIngestionStatus[] concurrent = await Task.WhenAll(
                ingestion.WriteAsync(source.Id, resource, new ScopeMetrics(), metric, token),
                ingestion.WriteAsync(source.Id, resource, new ScopeMetrics(), metric, token));
            Assert.IsTrue(concurrent.All(result => result == MetricIngestionStatus.Accepted));
            await using (ServiceObservabilityDbContext concurrentCheck = await factory.CreateDbContextAsync(token))
            {
                Assert.AreEqual(1, await concurrentCheck.MetricContexts.CountAsync(token));
                Assert.AreEqual(3, await concurrentCheck.MetricPoints.CountAsync(token));
                await concurrentCheck.MetricPoints.ExecuteDeleteAsync(token);
            }
            await Task.WhenAll(
                new MetricRetentionCleanup(factory).RunAsync(token),
                ingestion.WriteAsync(source.Id, resource, new ScopeMetrics(), metric, token));
            await using ServiceObservabilityDbContext verify = await factory.CreateDbContextAsync(token);
            Assert.AreEqual(1, await verify.MetricPoints.CountAsync(token));
            Assert.AreEqual(1, await verify.MetricContexts.CountAsync(token));
        }, context.CancellationToken);
}
