using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using System.Net.Sockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Health;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Tests.Fixtures;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Resources;

namespace Vigiloom.Observability.Tests.Health;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HealthRunnerTests(TestContext context)
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task MigrationPreservesHealthEvidenceAndPolicyInvalidation(bool legacy) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (source, outer) =>
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
            {
                DbContextOptions<ServiceObservabilityDbContext> sourceOptions = Options(source.ConnectionString);
                DbContextOptions<ServiceObservabilityDbContext> targetOptions = Options(target.ConnectionString);
                Guid id = await SeedAsync(sourceOptions, 12345, token);
                Guid serviceId;
                await using (ServiceObservabilityDbContext targetDb = new(targetOptions)) await targetDb.Database.MigrateAsync(token);
                await using (ServiceObservabilityDbContext db = new(sourceOptions))
                {
                    MonitoredService service = await db.Services.SingleAsync(token);
                    serviceId = service.Id;
                    HealthTarget check = await db.HealthTargets.SingleAsync(token);
                    HealthNetworkPolicy policy = await db.HealthNetworkPolicies.SingleAsync(token);
                    HealthSchedule schedule = await db.HealthSchedules.SingleAsync(token);
                    DateTimeOffset observed = DateTimeOffset.UtcNow.AddSeconds(-10);
                    schedule.SetEvaluation(1, observed, 1, 1, observed, observed);
                    schedule.SetVersions(service.Version, null, check.Version, policy.Version);
                    db.HealthObservations.Add(new HealthObservation(id, 1, policy.Generation, service.Version,
                        null, check.Version, policy.Version, HealthObservationKind.Healthy, observed, observed));
                    await db.Database.ExecuteSqlAsync($"UPDATE service.HealthStateIntervals SET State = 1, Reason = 1, StartedAt = {observed} WHERE TargetId = {id}", token);
                    policy.ReplaceNetworks(["10.0.0.0/8"], observed.AddSeconds(1));
                    db.HealthNetworkRevisions.Add(new HealthNetworkRevision(policy, Guid.CreateVersion7(), observed.AddSeconds(1)));
                    db.TelemetryRetentionSettings.Add(new TelemetryRetentionSetting { LogDays = 45, TraceDays = 21 });
                    TraceContext traceContext = new() { ServiceId = service.Id, ResourcePayload = [1], ScopePayload = [2], ResourceSchemaUrl = "", ScopeSchemaUrl = "" };
                    db.TraceSpans.Add(new TraceSpan { ServiceId = service.Id, Context = traceContext, StartedAt = observed, EndedAt = observed,
                        ReceivedAt = observed, TraceId = Enumerable.Repeat((byte)1, 16).ToArray(), SpanId = Enumerable.Repeat((byte)2, 8).ToArray(), SpanPayload = [3] });
                    MetricContext metricContext = new()
                    { ServiceId = service.Id, ResourcePayload = [4], ScopePayload = [5], MetricPayload = [6],
                        MetricName = "migration.test", ResourceSchemaUrl = "", ScopeSchemaUrl = "" };
                    db.MetricPoints.Add(new MetricPoint { ServiceId = service.Id, Context = metricContext, OccurredAt = observed,
                        ReceivedAt = observed, Kind = 1, PointPayload = [7] });
                    await db.SaveChangesAsync(token);
                    await db.Database.ExecuteSqlAsync($"UPDATE service.HealthSchedules SET Generation = 42, LeaseUntil = SYSDATETIMEOFFSET() WHERE TargetId = {id}", token);
                }
                if (legacy)
                {
                    await using ServiceObservabilityDbContext old = new(sourceOptions);
                    await old.GetService<IMigrator>().MigrateAsync("20261221142520_OtlpNetworkPolicy", token);
                }
                await ObservabilityDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, token);
                await using ServiceObservabilityDbContext verify = new(targetOptions);
                HealthSchedule result = await verify.HealthSchedules.SingleAsync(token);
                Assert.AreSequenceEqual((await verify.Services.SingleAsync(token)).Version, result.ServiceVersion);
                Assert.AreSequenceEqual((await verify.HealthTargets.SingleAsync(token)).Version, result.TargetVersion);
                Assert.AreSequenceEqual(new byte[8], result.NetworkVersion);
                Assert.AreEqual(42L, result.LastTransitionGeneration);
                Assert.IsNull(result.LeaseUntil);
                Assert.AreEqual(1, await verify.HealthStateIntervals.CountAsync(token));
                TelemetryRetentionSetting retention = await verify.TelemetryRetentionSettings.SingleAsync(token);
                Assert.AreEqual(45, retention.LogDays);
                Assert.AreEqual(21, retention.TraceDays);
                TraceSpan span = await verify.TraceSpans.Include(item => item.Context).SingleAsync(token);
                Assert.AreEqual(serviceId, span.ServiceId);
                Assert.AreSequenceEqual(new byte[] { 3 }, span.SpanPayload);
                Assert.AreSequenceEqual(new byte[] { 1 }, span.Context.ResourcePayload);
                MetricPoint metric = await verify.MetricPoints.Include(item => item.Context).SingleAsync(token);
                Assert.AreEqual(serviceId, metric.ServiceId);
                Assert.AreEqual("migration.test", metric.Context.MetricName);
                Assert.AreSequenceEqual(new byte[] { 7 }, metric.PointPayload);
                HealthStatusReader? reader = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(targetOptions));
                Assert.AreEqual(ServiceHealthState.Unknown, (await reader.ReadAsync(serviceId, token))!.State);
                HealthStore store = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(targetOptions));
                HealthLease lease = Assert.ContainsSingle(await store.ClaimAsync(1, token));
                HealthWork? work = await store.LoadAsync(lease, token);
                HealthNetworkSnapshot? network = await store.NetworkAsync(token);
                Assert.IsNotNull(work);
                Assert.IsNotNull(network);
                Assert.IsTrue(await store.CommitAsync(work, network, HealthObservationKind.Healthy, DateTimeOffset.UtcNow, token));
            }, outer), context.CancellationToken);

    [TestMethod]
    public Task ConfirmedHealthChanges_EmitOrderedTransitions() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
            Guid targetId = await SeedAsync(options, 12345, token);
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            RecordingHealthSink recording = new();
            HealthStore store = new(factory, [recording]);
            async Task Observe(HealthObservationKind kind)
            {
                await using (ServiceObservabilityDbContext db = new(options))
                    await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthSchedules] SET [DueAt] = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE [TargetId] = {targetId}", token);
                HealthLease lease = Assert.ContainsSingle(await store.ClaimAsync(1, token));
                HealthWork? work = await store.LoadAsync(lease, token);
                HealthNetworkSnapshot? network = await store.NetworkAsync(token);
                Assert.IsNotNull(work);
                Assert.IsNotNull(network);
                Assert.IsTrue(await store.CommitAsync(work, network, kind, await store.NowAsync(token), token));
            }
            await Observe(HealthObservationKind.Degraded);
            await Observe(HealthObservationKind.Degraded);
            Assert.AreEqual(ServiceHealthState.Degraded, recording.Transitions[^1].State);
            int beforeFailure = recording.Transitions.Count;
            for (int i = 0; i < 2; i++) await Observe(HealthObservationKind.Unhealthy);
            Assert.HasCount(beforeFailure, recording.Transitions);
            await Observe(HealthObservationKind.Unhealthy);
            Assert.AreEqual(ServiceHealthState.Unhealthy, recording.Transitions[^1].State);
            int beforeTimeout = recording.Transitions.Count;
            for (int i = 0; i < 2; i++) await Observe(HealthObservationKind.Timeout);
            Assert.HasCount(beforeTimeout, recording.Transitions);
            await Observe(HealthObservationKind.Timeout);
            Assert.AreEqual(ServiceHealthState.Unknown, recording.Transitions[^1].State);
            int beforeHealthy = recording.Transitions.Count;
            await Observe(HealthObservationKind.Healthy);
            Assert.HasCount(beforeHealthy, recording.Transitions);
            await Observe(HealthObservationKind.Healthy);
            Assert.AreEqual(ServiceHealthState.Healthy, recording.Transitions[^1].State);
            Assert.IsGreaterThan(1, recording.Transitions.Count);
            Assert.AreEqual(0L, recording.Transitions[0].PreviousTransitionGeneration);
            for (int i = 1; i < recording.Transitions.Count; i++)
                Assert.AreEqual(recording.Transitions[i - 1].Generation, recording.Transitions[i].PreviousTransitionGeneration);
            await using ServiceObservabilityDbContext verify = new(options);
            Assert.AreEqual(recording.Transitions[^1].Generation, (await verify.HealthSchedules.SingleAsync(token)).LastTransitionGeneration);
        }, context.CancellationToken);

    [TestMethod]
    public Task DeliveryFailure_RollsBackHealthObservationAndOutbox() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
            await SeedAsync(options, 12345, token);
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            await EnsureSchedulingAsync(database.ConnectionString, token);
            using HttpClient http = GroupClient();
            HealthStore store = new(factory, [CreateDeliverySink(http), new FailingHealthSink()]);
            HealthLease lease = Assert.ContainsSingle(await store.ClaimAsync(1, token));
            HealthWork? work = await store.LoadAsync(lease, token);
            HealthNetworkSnapshot? network = await store.NetworkAsync(token);
            Assert.IsNotNull(work);
            Assert.IsNotNull(network);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitAsync(work, network,
                HealthObservationKind.Degraded, DateTimeOffset.UtcNow, token));
            await using ServiceObservabilityDbContext db = new(options);
            Assert.AreEqual(0, await db.HealthObservations.CountAsync(token));
            Assert.AreEqual(1, await db.HealthStateIntervals.CountAsync(token));
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM scheduling.Outbox";
            Assert.AreEqual(0, (int)(await command.ExecuteScalarAsync(token))!);
        }, context.CancellationToken);

    [TestMethod]
    public Task HealthDelivery_IncludesGroupsReturnedByResources() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
            await SeedAsync(options, 12345, token);
            await EnsureSchedulingAsync(database.ConnectionString, token);
            using HttpClient http = GroupClient();
            HealthStore store = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), [CreateDeliverySink(http)]);
            HealthLease lease = Assert.ContainsSingle(await store.ClaimAsync(1, token));
            HealthWork? work = await store.LoadAsync(lease, token);
            HealthNetworkSnapshot? network = await store.NetworkAsync(token);
            Assert.IsNotNull(work);
            Assert.IsNotNull(network);
            Assert.IsTrue(await store.CommitAsync(work, network, HealthObservationKind.Degraded, await store.NowAsync(token), token));
            await using SqlConnection connection = new(database.ConnectionString);
            await connection.OpenAsync(token);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = "SELECT Payload FROM scheduling.Outbox";
            Infrastructure.Messaging.ServiceEvent? request = JsonSerializer.Deserialize<Vigiloom.Infrastructure.Messaging.ServiceEvent>((string)(await command.ExecuteScalarAsync(token))!);
            Assert.IsNotNull(request);
            HealthTransitionDelivery? delivery = JsonSerializer.Deserialize<HealthTransitionDelivery>(request.Payload);
            Assert.IsNotNull(delivery);
            Assert.AreEqual("Operations", Assert.ContainsSingle(delivery.Groups).Name);
        }, context.CancellationToken);

    private static async Task EnsureSchedulingAsync(string connection, CancellationToken token)
    {
        DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
        await using SchedulingDbContext db = new(options);
        await db.Database.MigrateAsync(token);
    }

    private static HttpClient GroupClient() => new(new GroupHandler()) { BaseAddress = new Uri("http://resources/") };

    private static EventHealthTransitionSink CreateDeliverySink(HttpClient http) =>
        new(http, new OutboxWriter([new TestOutboxHandler()]));

    private sealed class GroupHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = JsonContent.Create(new[] { new ResourceGroupSnapshot(Guid.CreateVersion7(), "Operations") }) });
    }

    private sealed class TestOutboxHandler : IOutboxHandler
    {
        public string MessageType => Vigiloom.Infrastructure.Messaging.EventOutboxHandler.Type;
        public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken token) => Task.CompletedTask;
    }

    private sealed class RecordingHealthSink : IHealthTransitionSink
    {
        public ServiceHealthState? LastState { get; private set; }
        public List<HealthTransition> Transitions { get; } = [];
        public Task RecordAsync(HealthTransition transition, System.Data.Common.DbConnection connection,
            System.Data.Common.DbTransaction transaction, CancellationToken token)
        {
            LastState = transition.State;
            Transitions.Add(transition);
            return Task.CompletedTask;
        }
    }

    private sealed class FailingHealthSink : IHealthTransitionSink
    {
        public Task RecordAsync(HealthTransition transition, System.Data.Common.DbConnection connection,
            System.Data.Common.DbTransaction transaction, CancellationToken token) => throw new InvalidOperationException("Simulated failure");
    }

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task RunOnce_ProbesAllowedEndpointAndSavesObservation() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancellation.CancelAfter(TimeSpan.FromSeconds(15));
            Task? server = null;
            try
            {
                DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
                Guid targetId = await SeedAsync(options, ((IPEndPoint)listener.LocalEndpoint).Port, token);
                server = ServeAsync(listener, null, null, cancellation.Token);
                using HealthRunner runner = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), TimeProvider.System);
                await runner.RunOnceAsync(cancellation.Token);
                await server;
                await using ServiceObservabilityDbContext db = new(options);
                HealthObservation observation = await db.HealthObservations.SingleAsync(token);
                Assert.AreEqual(targetId, observation.TargetId);
                Assert.AreEqual(HealthObservationKind.Healthy, observation.Kind);
                Assert.AreEqual(1L, observation.NetworkGeneration);
                HealthTarget target = await db.HealthTargets.SingleAsync(token);
                IReadOnlyList<HealthCheckObservation> latest = await new HealthObservationReader(new PooledDbContextFactory<ServiceObservabilityDbContext>(options)).LatestAsync(target.ServiceId, 1, token);
                Assert.HasCount(1, latest);
                Assert.AreEqual(targetId, latest[0].TargetId);
                Assert.AreEqual(Vigiloom.Contracts.Services.HealthCheckObservationKind.Healthy, latest[0].Kind);
                HealthSchedule schedule = await db.HealthSchedules.SingleAsync(token);
                Assert.IsNull(schedule.LeaseOwner);
                Assert.IsNull(schedule.LeaseUntil);
                Assert.IsGreaterThan(observation.ReceivedAt, schedule.DueAt);
            }
            finally
            {
                cancellation.Cancel(); listener.Stop();
                if (server is not null) try { await server; } catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
            }
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Restart_AfterAbandonedLease_ResumesAndRejectsOldResult() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancellation.CancelAfter(TimeSpan.FromSeconds(30));
            Task? server = null;
            try
            {
                DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
                Guid targetId = await SeedAsync(options, ((IPEndPoint)listener.LocalEndpoint).Port, token);
                PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
                HealthStore previousStore = new(factory);
                HealthLease lease = Assert.ContainsSingle(await previousStore.ClaimAsync(1, token));
                HealthWork? work = await previousStore.LoadAsync(lease, token);
                HealthNetworkSnapshot? network = await previousStore.NetworkAsync(token);
                Assert.IsNotNull(work);
                Assert.IsNotNull(network);

                // A second worker cannot take over until the previous worker's lease has expired.
                Assert.IsEmpty(await new HealthStore(factory).ClaimAsync(1, token));
                await using (ServiceObservabilityDbContext db = new(options))
                    await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthSchedules] SET [LeaseUntil] = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE [TargetId] = {targetId}", token);

                HealthLease replacement = Assert.ContainsSingle(await new HealthStore(factory).ClaimAsync(1, token));
                Assert.IsGreaterThan(lease.Generation, replacement.Generation);
                Assert.IsFalse(await previousStore.CommitAsync(work, network, HealthObservationKind.Unhealthy, DateTimeOffset.UtcNow, token));
                await using (ServiceObservabilityDbContext db = new(options))
                {
                    HealthSchedule held = await db.HealthSchedules.SingleAsync(token);
                    Assert.AreEqual(replacement.Owner, held.LeaseOwner);
                    Assert.AreEqual(replacement.Generation, held.Generation);
                    await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthSchedules] SET [LeaseUntil] = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE [TargetId] = {targetId}", token);
                }

                server = ServeAsync(listener, null, null, cancellation.Token);
                using (HealthRunner restarted = new(factory, TimeProvider.System))
                    await restarted.RunOnceAsync(cancellation.Token);
                await server;

                Assert.IsFalse(await previousStore.CommitAsync(work, network, HealthObservationKind.Unhealthy, DateTimeOffset.UtcNow, token));
                await using ServiceObservabilityDbContext verify = new(options);
                HealthObservation observation = await verify.HealthObservations.SingleAsync(token);
                Assert.AreEqual(targetId, observation.TargetId);
                Assert.AreEqual(HealthObservationKind.Healthy, observation.Kind);
                HealthSchedule schedule = await verify.HealthSchedules.SingleAsync(token);
                Assert.IsNull(schedule.LeaseOwner);
                Assert.IsNull(schedule.LeaseUntil);
                Assert.AreEqual((byte)EvaluatedHealth.Unknown, schedule.State);
            }
            finally
            {
                cancellation.Cancel(); listener.Stop();
                if (server is not null) try { await server; } catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
            }
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task TimedOutProbe_RecordsTimeout_AndSuccessfulChecksRecover() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancellation.CancelAfter(TimeSpan.FromSeconds(30));
            Task? server = null;
            Task? scan = null;
            HealthRunner? runner = null;
            Exception? failure = null;
            try
            {
                DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
                Guid targetId = await SeedAsync(options, ((IPEndPoint)listener.LocalEndpoint).Port, token);
                TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
                TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
                runner = new HealthRunner(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), TimeProvider.System);
                server = ServeAsync(listener, received, release, cancellation.Token);
                scan = runner.RunOnceAsync(cancellation.Token);
                await received.Task.WaitAsync(cancellation.Token);
                await scan;
                release.SetResult();
                try { await server; } catch (IOException) { }
                server = null;
                await using (ServiceObservabilityDbContext db = new(options))
                {
                    Assert.AreEqual(HealthObservationKind.Timeout, (await db.HealthObservations.SingleAsync(token)).Kind);
                    Assert.AreEqual((byte)EvaluatedHealth.Unknown, (await db.HealthSchedules.SingleAsync(token)).State);
                }

                for (int attempt = 0; attempt < 2; attempt++)
                {
                    await using (ServiceObservabilityDbContext db = new(options))
                        await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthSchedules] SET [DueAt] = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE [TargetId] = {targetId}", token);
                    server = ServeAsync(listener, null, null, cancellation.Token);
                    await runner.RunOnceAsync(cancellation.Token);
                    await server;
                    if (attempt == 0)
                    {
                        await using ServiceObservabilityDbContext db = new(options);
                        Assert.AreEqual((byte)EvaluatedHealth.Unknown, (await db.HealthSchedules.SingleAsync(token)).State);
                    }
                }
                await using ServiceObservabilityDbContext verify = new(options);
                Assert.AreSequenceEqual(new[] { HealthObservationKind.Timeout, HealthObservationKind.Healthy, HealthObservationKind.Healthy },
                    await verify.HealthObservations.OrderBy(x => x.LeaseGeneration).Select(x => x.Kind).ToArrayAsync(token));
                Assert.AreEqual((byte)EvaluatedHealth.Healthy, (await verify.HealthSchedules.SingleAsync(token)).State);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                await CleanupScanAsync(cancellation, listener, scan, runner, server, failure);
            }
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task TwoInstances_KeepProbeEvidenceAndAggregateAcrossRunnerRestart() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            TcpListener healthyListener = new(IPAddress.Loopback, 0);
            TcpListener degradedListener = new(IPAddress.Loopback, 0);
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancellation.CancelAfter(TimeSpan.FromSeconds(30));
            Task? servers = null;
            try
            {
                healthyListener.Start();
                degradedListener.Start();
                DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
                Guid healthyTarget = await SeedAsync(options, ((IPEndPoint)healthyListener.LocalEndpoint).Port, token);
                Guid serviceId, degradedTarget;
                await using (ServiceObservabilityDbContext db = new(options))
                {
                    serviceId = (await db.Services.SingleAsync(token)).Id;
                }
                async Task<Guid> ResolveAsync(string externalId)
                {
                    await using ServiceObservabilityDbContext db = new(options);
                    await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
                    InstanceResolution? result = await ServiceInstanceResolver.ResolveAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
                        serviceId, "orders", "prod", externalId, token);
                    Assert.AreEqual(InstanceResolutionStatus.Resolved, result.Status);
                    Assert.IsNotNull(result.InstanceId);
                    Assert.AreEqual(serviceId, result.Service!.ServiceId);
                    await transaction.CommitAsync(token);
                    return result.InstanceId.Value;
                }
                Guid healthyInstance = await ResolveAsync("node-a");
                Guid degradedInstance = await ResolveAsync("node-b");
                Assert.AreNotEqual(healthyInstance, degradedInstance);
                await using (ServiceObservabilityDbContext db = new(options))
                {
                    DateTimeOffset now = DateTimeOffset.UtcNow.AddSeconds(-1);
                    await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthTargets] SET [InstanceId] = {healthyInstance} WHERE [Id] = {healthyTarget}", token);
                    HealthTarget target = new(serviceId, degradedInstance, $"http://127.0.0.1:{((IPEndPoint)degradedListener.LocalEndpoint).Port}/health", 30, 5, 3, 2, now);
                    target.SetEnabled(true, now);
                    degradedTarget = target.Id;
                    db.HealthTargets.Add(target);
                    db.HealthSchedules.Add(new HealthSchedule(target.Id, true, now));
                    db.HealthStateIntervals.Add(new HealthStateInterval(target.Id, 0, 0, now));
                    await db.SaveChangesAsync(token);
                }

                PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
                for (int pass = 0; pass < 2; pass++)
                {
                    if (pass > 0)
                    {
                        await using ServiceObservabilityDbContext db = new(options);
                        await db.Database.ExecuteSqlRawAsync("UPDATE [service].[HealthSchedules] SET [DueAt] = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'))", token);
                    }
                    servers = Task.WhenAll(ServeAsync(healthyListener, null, null, cancellation.Token),
                        ServeAsync(degradedListener, null, null, cancellation.Token, degraded: true));
                    using HealthRunner runner = new(factory, TimeProvider.System);
                    await runner.RunOnceAsync(cancellation.Token);
                    await servers;
                }

                Assert.AreEqual(healthyInstance, await ResolveAsync("node-a"));
                Assert.AreEqual(degradedInstance, await ResolveAsync("node-b"));
                await using ServiceObservabilityDbContext verify = new(options);
                Assert.AreEqual(1, await verify.Services.CountAsync(token));
                Assert.AreEqual(2, await verify.Instances.CountAsync(token));
                Assert.AreEqual(healthyInstance, (await verify.HealthTargets.SingleAsync(x => x.Id == healthyTarget, token)).InstanceId);
                Assert.AreEqual(degradedInstance, (await verify.HealthTargets.SingleAsync(x => x.Id == degradedTarget, token)).InstanceId);
                DateTimeOffset checkEnd = await new HealthStore(factory).NowAsync(token);
                HealthObservationReader observations = new(factory);
                HealthObservationPage checks = await observations.HistoryAsync(serviceId, checkEnd.AddHours(-1), checkEnd, 1, token);
                Assert.HasCount(4, checks.Items);
                Assert.AreEqual(2, checks.Items.Count(x => x.InstanceName == "node-a" && x.Kind == HealthCheckObservationKind.Healthy));
                Assert.AreEqual(2, checks.Items.Count(x => x.InstanceName == "node-b" && x.Kind == HealthCheckObservationKind.Degraded));
                Assert.HasCount(2, await observations.LatestAsync(serviceId, 1, token));
                Assert.AreEqual((byte)EvaluatedHealth.Healthy, (await verify.HealthSchedules.SingleAsync(x => x.TargetId == healthyTarget, token)).State);
                Assert.AreEqual((byte)EvaluatedHealth.Degraded, (await verify.HealthSchedules.SingleAsync(x => x.TargetId == degradedTarget, token)).State);
                ServiceHealthStatus? status = await new HealthStatusReader(factory).ReadAsync(serviceId, token);
                Assert.IsNotNull(status);
                Assert.AreEqual(Vigiloom.Contracts.Services.ServiceHealthState.Degraded, status.State);
                DateTimeOffset start = await verify.HealthStateIntervals.MinAsync(x => x.StartedAt, token);
                DateTimeOffset end = await new HealthStore(factory).NowAsync(token);
                ServiceHealthHistory? history = await new HealthHistoryReader(factory).ReadAsync(serviceId, start, end, token);
                Vigiloom.Contracts.Workspace.MonitoringChange[] changes = await new HealthHistoryReader(factory)
                    .ReadChangesAsync(new([serviceId], start, end), token);
                Assert.AreEqual(Vigiloom.Contracts.Workspace.MonitoringChangeKind.ServiceDegraded, changes.First().Kind);
                Assert.IsEmpty(await new HealthHistoryReader(factory).ReadChangesAsync(new([Guid.CreateVersion7()], start, end), token));
                Assert.IsNotNull(history);
                Assert.AreEqual(Vigiloom.Contracts.Services.ServiceHealthState.Degraded, history.Intervals[^1].State);
                ServiceHealthInterval last = history.Intervals[^1];
                Assert.IsGreaterThan(last.Start, last.End);
                DateTimeOffset clippedStart = last.Start.AddTicks((last.End - last.Start).Ticks / 3);
                DateTimeOffset clippedEnd = last.Start.AddTicks((last.End - last.Start).Ticks * 2 / 3);
                ServiceHealthHistory? clipped = await new HealthHistoryReader(factory).ReadAsync(serviceId, clippedStart, clippedEnd, token);
                Assert.IsNotNull(clipped);
                ServiceHealthInterval interval = Assert.ContainsSingle(clipped.Intervals);
                Assert.AreEqual(clippedStart, interval.Start);
                Assert.AreEqual(clippedEnd, interval.End);
                Assert.AreEqual(Vigiloom.Contracts.Services.ServiceHealthState.Degraded, interval.State);

                // A second target recovers while the first one's open Healthy interval has stale evidence.
                HealthStateInterval degraded = await verify.HealthStateIntervals.SingleAsync(x =>
                    x.TargetId == degradedTarget && x.EndedAt == null, token);
                degraded.Close(end);
                verify.HealthStateIntervals.Add(new HealthStateInterval(degradedTarget, (byte)EvaluatedHealth.Healthy, 0, end));
                await verify.SaveChangesAsync(token);
                DateTimeOffset until = await new HealthStore(factory).NowAsync(token);
                HealthHistoryReader reader = new(factory);
                Assert.AreEqual(Vigiloom.Contracts.Workspace.MonitoringChangeKind.ServiceRecovered,
                    (await reader.ReadChangesAsync(new([serviceId], start, until), token)).First().Kind);
                await verify.HealthSchedules.Where(x => x.TargetId == healthyTarget)
                    .ExecuteUpdateAsync(update => update.SetProperty(x => x.EvidenceAt, start.AddHours(-1)), token);
                ServiceHealthHistory? stale = await reader.ReadAsync(serviceId, start, until, token);
                Assert.IsNotNull(stale);
                Assert.AreEqual(ServiceHealthState.Unknown, stale.Intervals[^1].State);
                Assert.DoesNotContain(x => x.Kind == Vigiloom.Contracts.Workspace.MonitoringChangeKind.ServiceRecovered,
                    await reader.ReadChangesAsync(new([serviceId], start, until), token));
            }
            finally
            {
                cancellation.Cancel();
                healthyListener.Stop();
                degradedListener.Stop();
                if (servers is not null) try { await servers; } catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
            }
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task TwoRecordedHealthyChecks_CreateARealHealthyInterval() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancellation.CancelAfter(TimeSpan.FromSeconds(15));
            Task? server = null;
            try
            {
                DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
                Guid targetId = await SeedAsync(options, ((IPEndPoint)listener.LocalEndpoint).Port, token);
                using HealthRunner runner = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), TimeProvider.System);
                server = ServeAsync(listener, null, null, cancellation.Token);
                await runner.RunOnceAsync(cancellation.Token);
                await server;
                await using (ServiceObservabilityDbContext db = new(options))
                    await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthSchedules] SET [DueAt] = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE [TargetId] = {targetId}", token);
                server = ServeAsync(listener, null, null, cancellation.Token);
                await runner.RunOnceAsync(cancellation.Token);
                await server;
                await using ServiceObservabilityDbContext verify = new(options);
                HealthStateInterval[] intervals = await verify.HealthStateIntervals.OrderBy(x => x.RowId).ToArrayAsync(token);
                Assert.HasCount(2, intervals);
                Assert.AreEqual((byte)EvaluatedHealth.Unknown, intervals[0].State);
                Assert.AreEqual((byte)EvaluatedHealth.Healthy, intervals[1].State);
                Assert.AreEqual(intervals[0].EndedAt, intervals[1].StartedAt);
                Assert.IsNull(intervals[1].EndedAt);
                Assert.AreEqual(2, await verify.HealthObservations.CountAsync(x => x.Kind == HealthObservationKind.Healthy, token));
                Assert.AreEqual((byte)EvaluatedHealth.Healthy, (await verify.HealthSchedules.SingleAsync(token)).State);
                Guid serviceId = (await verify.HealthTargets.SingleAsync(token)).ServiceId;
                PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
                HealthStatusReader status = new(factory);
                Assert.AreEqual(new Vigiloom.Contracts.Services.ServiceHealthStatus(Vigiloom.Contracts.Services.ServiceHealthState.Healthy, 1, 0), await status.ReadAsync(serviceId, token));
                HealthHistoryReader history = new(factory);
                DateTimeOffset end = await new HealthStore(factory).NowAsync(token);
                ServiceHealthHistory? historical = await history.ReadAsync(serviceId, intervals[0].StartedAt, end, token);
                Assert.IsNotNull(historical);
                Assert.AreEqual(Vigiloom.Contracts.Services.ServiceHealthState.Healthy, historical.Intervals[^1].State);
                Assert.IsGreaterThan(0, historical.Coverage);
                DateTimeOffset futureEvidence = DateTimeOffset.UtcNow.AddMinutes(5);
                await verify.Database.ExecuteSqlAsync($"UPDATE [service].[HealthSchedules] SET [EvidenceAt] = {futureEvidence}, [LastEvaluatedAt] = {futureEvidence} WHERE [TargetId] = {targetId}", token);
                Assert.AreEqual(new Vigiloom.Contracts.Services.ServiceHealthStatus(Vigiloom.Contracts.Services.ServiceHealthState.Unknown, 1, 1, Vigiloom.Contracts.Services.ServiceHealthUnknownReason.Invalidated), await status.ReadAsync(serviceId, token));
                historical = await history.ReadAsync(serviceId, intervals[0].StartedAt, end, token);
                Assert.IsNotNull(historical);
                Assert.AreEqual(Vigiloom.Contracts.Services.ServiceHealthState.Unknown, historical.Intervals[^1].State);
                DateTimeOffset oldEvidence = DateTimeOffset.UtcNow.AddSeconds(-70);
                await verify.Database.ExecuteSqlAsync($"UPDATE [service].[HealthSchedules] SET [EvidenceAt] = {oldEvidence}, [LastEvaluatedAt] = {oldEvidence} WHERE [TargetId] = {targetId}", token);
                Assert.AreEqual(new Vigiloom.Contracts.Services.ServiceHealthStatus(Vigiloom.Contracts.Services.ServiceHealthState.Unknown, 1, 1, Vigiloom.Contracts.Services.ServiceHealthUnknownReason.Expired), await status.ReadAsync(serviceId, token));
            }
            finally
            {
                cancellation.Cancel(); listener.Stop();
                if (server is not null) try { await server; } catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
            }
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task ServiceResumed_RequiresNewRecoveryEvidence() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancellation.CancelAfter(TimeSpan.FromSeconds(30));
            Task? server = null;
            try
            {
                DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
                Guid targetId = await SeedAsync(options, ((IPEndPoint)listener.LocalEndpoint).Port, token);
                using HealthRunner runner = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), TimeProvider.System);
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    if (attempt == 2)
                    {
                        await using ServiceObservabilityDbContext db = new(options);
                        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                        MonitoredService service = await db.Services.SingleAsync(token);
                        DateTimeOffset stoppedAt = await DiscoveryTransaction.NowAsync(db, token);
                        await HealthInvalidation.ServiceAsync(db, service.Id, stoppedAt, token);
                        service.Revoke(stoppedAt);
                        await db.SaveChangesAsync(token);
                        await tx.CommitAsync(token);
                        HealthStateInterval[] stoppedIntervals = await db.HealthStateIntervals.AsNoTracking().OrderBy(x => x.RowId).ToArrayAsync(token);
                        Assert.AreEqual(stoppedAt, stoppedIntervals[1].EndedAt);
                        Assert.AreEqual(stoppedAt, stoppedIntervals[2].StartedAt);
                        Assert.IsLessThan(stoppedAt, stoppedIntervals[1].StartedAt);
                        service.Resume(DateTimeOffset.UtcNow);
                        await db.SaveChangesAsync(token);
                    }
                    await using (ServiceObservabilityDbContext db = new(options))
                        await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthSchedules] SET [DueAt] = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE [TargetId] = {targetId}", token);
                    server = ServeAsync(listener, null, null, cancellation.Token);
                    await runner.RunOnceAsync(cancellation.Token);
                    await server;
                    await using ServiceObservabilityDbContext verify = new(options);
                    HealthSchedule schedule = await verify.HealthSchedules.SingleAsync(token);
                    if (attempt == 1) Assert.AreEqual((byte)EvaluatedHealth.Healthy, schedule.State);
                    if (attempt == 2)
                    {
                        Assert.AreEqual((byte)EvaluatedHealth.Unknown, schedule.State);
                        Assert.AreEqual(1, schedule.StreakCount);
                    }
                    if (attempt == 3) Assert.AreEqual((byte)EvaluatedHealth.Healthy, schedule.State);
                }
                await using ServiceObservabilityDbContext final = new(options);
                HealthStateInterval[] intervals = await final.HealthStateIntervals.OrderBy(x => x.RowId).ToArrayAsync(token);
                Assert.HasCount(4, intervals);
                Assert.AreEqual((byte)EvaluatedHealth.Unknown, intervals[2].State);
                Assert.AreEqual((byte)EvaluatedHealth.Healthy, intervals[3].State);
                DateTimeOffset policyChangedAt;
                await using (ServiceObservabilityDbContext db = new(options))
                {
                    policyChangedAt = await DiscoveryTransaction.NowAsync(db, token);
                    HealthNetworkPolicy policy = await db.HealthNetworkPolicies.SingleAsync(token);
                    policy.ReplaceNetworks(["127.0.0.0/8"], policyChangedAt);
                    db.HealthNetworkRevisions.Add(new HealthNetworkRevision(policy, Guid.CreateVersion7(), policyChangedAt));
                    await db.SaveChangesAsync(token);
                    await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthSchedules] SET [DueAt] = DATEADD(second,-1,TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')) WHERE [TargetId] = {targetId}", token);
                }
                server = ServeAsync(listener, null, null, cancellation.Token);
                await runner.RunOnceAsync(cancellation.Token);
                await server;
                await using ServiceObservabilityDbContext afterPolicy = new(options);
                HealthStateInterval[] changed = await afterPolicy.HealthStateIntervals.OrderBy(x => x.RowId).ToArrayAsync(token);
                Assert.HasCount(5, changed);
                Assert.AreEqual(policyChangedAt, changed[3].EndedAt);
                Assert.AreEqual(policyChangedAt, changed[4].StartedAt);
                Assert.AreEqual((byte)EvaluatedHealth.Unknown, (await afterPolicy.HealthSchedules.SingleAsync(token)).State);
            }
            finally
            {
                cancellation.Cancel(); listener.Stop();
                if (server is not null) try { await server; } catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
            }
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task DelayedObservation_IsExpiredAtItsEvidenceDeadline() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
            Guid targetId = await SeedAsync(options, 12345, token);
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            RecordingHealthSink sink = new();
            HealthStore store = new(factory, [sink]);
            DateTimeOffset observedAt = (await store.NowAsync(token)).AddSeconds(-100);
            await using (ServiceObservabilityDbContext db = new(options))
                await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthStateIntervals] SET [StartedAt] = {observedAt.AddSeconds(-10)} WHERE [TargetId] = {targetId}", token);
            HealthLease lease = Assert.ContainsSingle(await store.ClaimAsync(1, token));
            HealthWork? work = await store.LoadAsync(lease, token);
            HealthNetworkSnapshot? network = await store.NetworkAsync(token);
            Assert.IsNotNull(work);
            Assert.IsNotNull(network);
            Assert.IsTrue(await store.CommitAsync(work, network, HealthObservationKind.Degraded, observedAt, token));
            await using ServiceObservabilityDbContext verify = new(options);
            HealthStateInterval[] intervals = await verify.HealthStateIntervals.OrderBy(x => x.RowId).ToArrayAsync(token);
            Assert.HasCount(3, intervals);
            Assert.AreEqual((byte)EvaluatedHealth.Degraded, intervals[1].State);
            Assert.AreEqual(observedAt, intervals[1].StartedAt);
            Assert.AreEqual(observedAt.AddSeconds(65), intervals[1].EndedAt);
            Assert.AreEqual((byte)EvaluatedHealth.Unknown, intervals[2].State);
            Assert.AreEqual((byte)EvaluatedHealth.Unknown, (await verify.HealthSchedules.SingleAsync(token)).State);
            Assert.IsNull(sink.LastState);
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task PolicyChangeBeforeExpiry_EndsHistoryAtPolicyBoundary(bool invalidateService) =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
            Guid targetId = await SeedAsync(options, 12345, token);
            DateTimeOffset observed = DateTimeOffset.UtcNow.AddSeconds(-100);
            DateTimeOffset changed = observed.AddSeconds(10);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                MonitoredService service = await db.Services.SingleAsync(token);
                HealthTarget target = await db.HealthTargets.SingleAsync(token);
                HealthNetworkPolicy policy = await db.HealthNetworkPolicies.SingleAsync(token);
                HealthSchedule schedule = await db.HealthSchedules.SingleAsync(token);
                schedule.SetEvaluation(1, observed, 1, 2, observed, observed);
                schedule.SetVersions(service.Version, null, target.Version, policy.Version);
                db.HealthObservations.Add(new HealthObservation(targetId, 1, policy.Generation, service.Version,
                    null, target.Version, policy.Version, HealthObservationKind.Healthy, observed, observed));
                await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthStateIntervals] SET [State] = 1, [Reason] = 1, [StartedAt] = {observed} WHERE [TargetId] = {targetId}", token);
                policy.ReplaceNetworks([], changed);
                db.HealthNetworkRevisions.Add(new HealthNetworkRevision(policy, Guid.CreateVersion7(), changed));
                await db.SaveChangesAsync(token);
            }
            RecordingHealthSink recording = new();
            if (invalidateService)
            {
                await using ServiceObservabilityDbContext db = new(options);
                await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
                MonitoredService service = await db.Services.SingleAsync(token);
                await HealthInvalidation.ServiceAsync(db, service.Id, await DiscoveryTransaction.NowAsync(db, token), token, [recording]);
                await db.SaveChangesAsync(token);
                await tx.CommitAsync(token);
            }
            else
            {
                using HealthRunner runner = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), TimeProvider.System, [recording]);
                await runner.ExpireStaleAsync(token);
            }
            await using ServiceObservabilityDbContext verify = new(options);
            HealthStateInterval[] intervals = await verify.HealthStateIntervals.OrderBy(x => x.RowId).ToArrayAsync(token);
            Assert.HasCount(2, intervals);
            Assert.AreEqual(changed, intervals[0].EndedAt);
            Assert.AreEqual(changed, intervals[1].StartedAt);
            Assert.AreEqual((byte)EvaluatedHealth.Unknown, intervals[1].State);
            Assert.HasCount(1, recording.Transitions);
            Assert.AreEqual(changed, recording.Transitions[0].ObservedAt);
            Assert.AreEqual(ServiceHealthState.Unknown, recording.Transitions[0].State);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task ExpiryWithoutNewObservation_ClosesAtEvidenceDeadlineOnce() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
            Guid targetId = await SeedAsync(options, 12345, token);
            DateTimeOffset evidence = DateTimeOffset.UtcNow.AddSeconds(-70);
            DateTimeOffset start = evidence.AddSeconds(-30);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthSchedules] SET [State] = 1, [EvidenceAt] = {evidence}, [Streak] = 1, [StreakCount] = 2, [StreakAt] = {evidence}, [LastEvaluatedAt] = {evidence}, [NetworkVersion] = (SELECT [Version] FROM [service].[HealthNetworkPolicies] WHERE [Name] = 'central') WHERE [TargetId] = {targetId}", token);
                await db.Database.ExecuteSqlAsync($"UPDATE [service].[HealthStateIntervals] SET [State] = 1, [Reason] = 1, [StartedAt] = {start} WHERE [TargetId] = {targetId}", token);
            }
            RecordingHealthSink recording = new();
            using HealthRunner runner = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), TimeProvider.System, [recording]);
            await Task.WhenAll(runner.ExpireStaleAsync(token), runner.ExpireStaleAsync(token));
            await using ServiceObservabilityDbContext verify = new(options);
            HealthStateInterval[] intervals = await verify.HealthStateIntervals.OrderBy(x => x.RowId).ToArrayAsync(token);
            Assert.HasCount(2, intervals);
            Assert.AreEqual(evidence.AddSeconds(65), intervals[0].EndedAt);
            Assert.AreEqual(intervals[0].EndedAt, intervals[1].StartedAt);
            Assert.AreEqual((byte)EvaluatedHealth.Unknown, intervals[1].State);
            Assert.AreEqual(0, await verify.HealthObservations.CountAsync(token));
            Assert.HasCount(1, recording.Transitions);
            Assert.AreEqual(ServiceHealthState.Unknown, recording.Transitions[0].State);
            Assert.AreEqual(recording.Transitions[0].Generation, (await verify.HealthSchedules.SingleAsync(token)).LastTransitionGeneration);
        }, context.CancellationToken);

    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(4)]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task RunOnce_RejectsObservationAfterAuthorizationOrSettingsChange(int change) =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancellation.CancelAfter(TimeSpan.FromSeconds(15));
            TaskCompletionSource requestReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? server = null;
            Task? scan = null;
            HealthRunner? runner = null;
            Exception? failure = null;
            try
            {
                DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
                Guid targetId = await SeedAsync(options, ((IPEndPoint)listener.LocalEndpoint).Port, token);
                server = ServeAsync(listener, requestReceived, release, cancellation.Token);
                runner = new HealthRunner(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), TimeProvider.System);
                scan = runner.RunOnceAsync(cancellation.Token);
                await requestReceived.Task.WaitAsync(cancellation.Token);
                await using (ServiceObservabilityDbContext db = new(options))
                {
                    if (change == 4)
                    {
                        MonitoredService service = await db.Services.SingleAsync(token);
                        ServiceCollectionAdministration manager = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), new NoopAuditWriter());
                        Assert.AreEqual(ServiceCollectionStatus.Updated, await manager.SetArchivedAsync(service.Id, Convert.ToBase64String(service.Version), true, Guid.CreateVersion7(), token));
                    }
                    else if (change == 1) (await db.HealthNetworkPolicies.SingleAsync(token)).ReplaceNetworks([], DateTimeOffset.UtcNow);
                    else if (change == 3) (await db.Services.SingleAsync(token)).Revoke(DateTimeOffset.UtcNow);
                    else if (change == 2)
                    {
                        MonitoredService service = await db.Services.SingleAsync(token);
                        service.Revoke(DateTimeOffset.UtcNow);
                        await db.SaveChangesAsync(token);
                        service.Resume(DateTimeOffset.UtcNow);
                    }
                    else
                    {
                        (await db.HealthTargets.SingleAsync(token)).SetEnabled(false, DateTimeOffset.UtcNow);
                        (await db.HealthSchedules.SingleAsync(token)).Reset(false, DateTimeOffset.UtcNow);
                    }
                    await db.SaveChangesAsync(token);
                }
                release.SetResult();
                await scan;
                await server;
                await using ServiceObservabilityDbContext verify = new(options);
                Assert.AreEqual(0, await verify.HealthObservations.CountAsync(token));
                if (change == 0) Assert.IsFalse((await verify.HealthSchedules.SingleAsync(x => x.TargetId == targetId, token)).Enabled);
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                await CleanupScanAsync(cancellation, listener, scan, runner, server, failure);
            }
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task PolicyRefresh_CancelsAnInFlightProbeWithoutWaitingForScan() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            using CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
            cancellation.CancelAfter(TimeSpan.FromSeconds(15));
            TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? server = null;
            Task? scan = null;
            HealthRunner? runner = null;
            Exception? failure = null;
            try
            {
                DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
                await SeedAsync(options, ((IPEndPoint)listener.LocalEndpoint).Port, token);
                server = ServeAsync(listener, received, release, cancellation.Token);
                runner = new HealthRunner(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), TimeProvider.System);
                scan = runner.RunOnceAsync(cancellation.Token);
                await received.Task.WaitAsync(cancellation.Token);
                await using (ServiceObservabilityDbContext db = new(options))
                {
                    (await db.HealthNetworkPolicies.SingleAsync(token)).ReplaceNetworks([], DateTimeOffset.UtcNow);
                    await db.SaveChangesAsync(token);
                }
                await runner.RefreshNetworkPolicyAsync(cancellation.Token);
                await scan.WaitAsync(TimeSpan.FromSeconds(3), cancellation.Token);
                await using ServiceObservabilityDbContext verify = new(options);
                Assert.AreEqual(0, await verify.HealthObservations.CountAsync(token));
            }
            catch (Exception ex) { failure = ex; }
            finally
            {
                await CleanupScanAsync(cancellation, listener, scan, runner, server, failure);
            }
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task WorkerKeepsProbingWhileOneRequestIsBlocked() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            const int fastCount = HealthRunner.Concurrency;
            using TcpListener slow = new(IPAddress.Loopback, 0);
            using TcpListener fast = new(IPAddress.Loopback, 0);
            slow.Start();
            fast.Start();
            DbContextOptions<ServiceObservabilityDbContext> options = Options(database.ConnectionString);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                DateTimeOffset now = DateTimeOffset.UtcNow.AddSeconds(-2);
                db.HealthNetworkPolicies.Add(new HealthNetworkPolicy(["127.0.0.0/8"], now));
                for (int i = 0; i <= fastCount; i++)
                {
                    int port = ((IPEndPoint)(i == 0 ? slow : fast).LocalEndpoint).Port;
                    MonitoredService service = new(new ServiceCandidate(false, $"orders-{i}", "prod", $"Orders {i}", now), now);
                    HealthTarget target = new(service.Id, null, $"http://127.0.0.1:{port}/health", 120, 60, 3, 2, now);
                    target.SetEnabled(true, now);
                    db.Services.Add(service);
                    db.HealthTargets.Add(target);
                    db.HealthSchedules.Add(new HealthSchedule(target.Id, true, now.AddMilliseconds(i)));
                    db.HealthStateIntervals.Add(new HealthStateInterval(target.Id, 0, 0, now));
                }
                await db.SaveChangesAsync(token);
            }

            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            stop.CancelAfter(TimeSpan.FromSeconds(30));
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource[] received = Enumerable.Range(0, fastCount)
                .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
            using HealthRunner runner = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options), TimeProvider.System);
            using HealthWorker worker = new(runner, Microsoft.Extensions.Logging.Abstractions.NullLogger<HealthWorker>.Instance);
            TaskCompletionSource hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task blocked = ServeAsync(slow, received[0], hold, stop.Token);
            Task[] peers = received.Skip(1).Select(signal => ServeAsync(fast, signal, release, stop.Token)).ToArray();
            try
            {
                await worker.StartAsync(stop.Token);
                await Task.WhenAll(received.Select(signal => signal.Task)).WaitAsync(stop.Token);
                await using ServiceObservabilityDbContext db = new(options);
                Assert.AreEqual(HealthRunner.Concurrency, await db.HealthSchedules.CountAsync(x => x.LeaseOwner != null, stop.Token));

                // Keep the first target blocked while all remaining requests, including the next claim, finish.
                release.SetResult();
                await Task.WhenAll(peers);
                await ServeAsync(fast, null, null, stop.Token);
                while (await db.HealthObservations.CountAsync(stop.Token) < fastCount)
                    await Task.Delay(25, stop.Token);
                Assert.AreEqual(fastCount, await db.HealthObservations.Where(x => x.Kind == HealthObservationKind.Healthy)
                    .Select(x => x.TargetId).Distinct().CountAsync(stop.Token));
                Assert.IsFalse(blocked.IsCompleted);
            }
            finally
            {
                await stop.CancelAsync();
                await worker.StopAsync(CancellationToken.None);
                try { await Task.WhenAll(peers.Append(blocked)); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }, context.CancellationToken);

    private static async Task CleanupScanAsync(CancellationTokenSource cancellation, TcpListener listener,
        Task? scan, HealthRunner? runner, Task? server, Exception? failure)
    {
        cancellation.Cancel();
        listener.Stop();
        List<Exception> errors = new();
        if (scan is not null)
            try { await scan; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
            catch (Exception ex) { if (!ReferenceEquals(ex, failure)) errors.Add(ex); }
        try { runner?.Dispose(); } catch (Exception ex) { errors.Add(ex); }
        if (server is not null)
            try { await server; }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException) { }
            catch (Exception ex) { if (!ReferenceEquals(ex, failure)) errors.Add(ex); }
        if (errors.Count > 0)
        {
            if (failure is not null) errors.Insert(0, failure);
            throw new AggregateException(errors);
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private static DbContextOptions<ServiceObservabilityDbContext> Options(string connection) =>
        new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;

    private static async Task<Guid> SeedAsync(DbContextOptions<ServiceObservabilityDbContext> options, int port, CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = new(options);
        await db.Database.MigrateAsync(token);
        DateTimeOffset now = DateTimeOffset.UtcNow.AddSeconds(-1);
        MonitoredService service = new(new ServiceCandidate(false, "orders", "prod", "Orders", now), now);
        HealthTarget target = new(service.Id, null, $"http://127.0.0.1:{port}/health", 30, 5, 3, 2, now);
        target.SetEnabled(true, now);
        db.Services.Add(service); db.HealthTargets.Add(target);
        db.HealthSchedules.Add(new HealthSchedule(target.Id, true, now));
        db.HealthStateIntervals.Add(new HealthStateInterval(target.Id, 0, 0, now));
        db.HealthNetworkPolicies.Add(new HealthNetworkPolicy(["127.0.0.0/8"], now));
        await db.SaveChangesAsync(token);
        return target.Id;
    }

    private static async Task ServeAsync(TcpListener listener, TaskCompletionSource? received, TaskCompletionSource? release, CancellationToken token, bool degraded = false)
    {
        using TcpClient peer = await listener.AcceptTcpClientAsync(token);
        await using NetworkStream stream = peer.GetStream();
        using StreamReader reader = new(stream, Encoding.ASCII, leaveOpen: true);
        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(token))) { }
        received?.SetResult();
        if (release is not null) await release.Task.WaitAsync(token);
        byte[] response = degraded
            ? "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 8\r\nConnection: close\r\n\r\nDegraded"u8.ToArray()
            : "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 7\r\nConnection: close\r\n\r\nHealthy"u8.ToArray();
        await stream.WriteAsync(response, token);
    }
}
