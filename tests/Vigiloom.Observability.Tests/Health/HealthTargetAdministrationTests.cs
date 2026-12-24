using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Persistence;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Health;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Tests.Fixtures;

namespace Vigiloom.Observability.Tests.Health;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HealthTargetAdministrationTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task SelfHeartbeatsUseDatabaseTimeAcrossClockSkew() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            HealthStore store = new(factory);
            DateTimeOffset now = await store.NowAsync(token);
            MonitoredService service = MonitoredService.FromResource(Guid.CreateVersion7(), true, "Vigiloom.Web", "Production", "Web", now);
            await using (ServiceObservabilityDbContext db = await factory.CreateDbContextAsync(token))
            {
                db.Services.Add(service);
                await db.SaveChangesAsync(token);
            }
            SelfHealthReport report = new(service.ServiceKey, service.Environment, "web-1", Guid.CreateVersion7(),
                now.AddSeconds(-5), HealthCheckObservationKind.Healthy);
            Guid? target = await new SelfHealthRegistration(factory).GetTargetAsync(report, token);
            Assert.IsNotNull(target);
            Assert.IsTrue(await store.CommitPushAsync(target.Value, null, report.ReportId, report.ObservedAt, HealthObservationKind.Healthy, token));
            Guid nextId = Guid.CreateVersion7();
            DateTimeOffset fastClock = (await store.NowAsync(token)).AddSeconds(5);
            Assert.IsTrue(await store.CommitPushAsync(target.Value, null, nextId, fastClock, HealthObservationKind.Degraded, token));
            Assert.IsTrue(await store.CommitPushAsync(target.Value, null, nextId, fastClock, HealthObservationKind.Degraded, token));
            await using ServiceObservabilityDbContext verify = await factory.CreateDbContextAsync(token);
            HealthObservation[] observations = await verify.HealthObservations.Where(x => x.TargetId == target.Value).ToArrayAsync(token);
            Assert.HasCount(2, observations);
            Assert.IsTrue(observations.All(x => x.ObservedAt == x.ReceivedAt));
            Assert.AreEqual(ServiceHealthState.Degraded, (await new HealthStatusReader(factory).ReadAsync(service.Id, token))!.State);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task PushedHealthUsesSourceAndFeedsStatusHistory() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = new(new ServiceCandidate(false, "orders", "prod", "Orders", now), now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                service.SetReportKey(Guid.CreateVersion7(), new byte[32], now);
                db.Services.Add(service); await db.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            HealthTargetAdministration admin = new(factory, TimeProvider.System, new OperationAuditWriter());
            HealthTargetResult? created = await admin.CreateAsync(new(service.Id, null,
                new("", 30, 5, 1, 1, true, "", HealthCollectionMode.Push)), Guid.CreateVersion7(), token);
            Assert.AreEqual(HealthTargetStatus.Saved, created.Status);
            Guid targetId = created.Target!.Id;
            HealthStore store = new(factory);
            Assert.IsEmpty(await store.ClaimAsync(1, token));
            Guid reportId = Guid.CreateVersion7();
            DateTimeOffset reportedAt = await store.NowAsync(token);
            Assert.IsFalse(await store.CommitPushAsync(targetId, service.ReportKeyId, Guid.CreateVersion7(), reportedAt.AddMinutes(1), HealthObservationKind.Healthy, token));
            Assert.IsFalse(await store.CommitPushAsync(targetId, Guid.CreateVersion7(), reportId, reportedAt, HealthObservationKind.Healthy, token));
            Assert.IsTrue(await store.CommitPushAsync(targetId, service.ReportKeyId, reportId, reportedAt, HealthObservationKind.Healthy, token));
            Assert.IsTrue(await store.CommitPushAsync(targetId, service.ReportKeyId, reportId, reportedAt, HealthObservationKind.Healthy, token));
            Assert.IsFalse(await store.CommitPushAsync(targetId, service.ReportKeyId, Guid.CreateVersion7(), reportedAt.AddSeconds(-1), HealthObservationKind.Unhealthy, token));
            ServiceHealthStatus? status = await new HealthStatusReader(factory).ReadAsync(service.Id, token);
            Assert.AreEqual(ServiceHealthState.Healthy, status!.State);
            await using ServiceObservabilityDbContext verify = await factory.CreateDbContextAsync(token);
            HealthObservation observation = await verify.HealthObservations.SingleAsync(x => x.TargetId == targetId, token);
            Assert.IsNull(observation.NetworkGeneration);
            Assert.IsNull(observation.NetworkVersion);
            Assert.IsTrue(await verify.HealthStateIntervals.AnyAsync(x => x.TargetId == targetId && x.State == (byte)ServiceHealthState.Healthy, token));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Save_UsesServiceAuthorizationVersionAndAtomicAudit() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> serviceOptions = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DbContextOptions<OperationsDbContext> operationOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = new(new ServiceCandidate(false, "orders", "prod", "Orders", now), now);
            await using (ServiceObservabilityDbContext db = new(serviceOptions))
            {

                db.Services.Add(service);
                await db.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(serviceOptions);
            HealthTargetAdministration? administration = new(factory, TimeProvider.System, new OperationAuditWriter());
            Guid actor = Guid.CreateVersion7();
            HealthTargetInput input = new("https://example.test/health?tag=ready", 30, 5, 3, 2, true, "");
            HealthTargetResult? created = await administration.CreateAsync(new(service.Id, null, input), actor, token);
            Assert.AreEqual(HealthTargetStatus.Saved, created.Status);
            Assert.IsNotNull(created.Target);
            string oldVersion = created.Target.Version;
            HealthTargetResult? updated = await administration.UpdateAsync(created.Target.Id, input with { IntervalSeconds = 60, Version = oldVersion }, actor, token);
            Assert.AreEqual(HealthTargetStatus.Saved, updated.Status);
            HealthTargetResult conflict = await administration.UpdateAsync(created.Target.Id, input with { Version = oldVersion }, actor, token);
            Assert.AreEqual(HealthTargetStatus.Conflict, conflict.Status);

            HealthTargetAdministration failing = new(factory, TimeProvider.System, new FailingAudit());
            await Assert.ThrowsAsync<InvalidOperationException>(() => failing.UpdateAsync(created.Target.Id,
                input with { IntervalSeconds = 120, Version = updated.Target!.Version }, actor, token));
            Assert.AreEqual(60, (await administration.GetAsync(created.Target.Id, token))!.IntervalSeconds);
            OperationAuditQueryService audit = new(new PooledDbContextFactory<OperationsDbContext>(operationOptions));
            OperationAuditPage? events = await audit.QueryHealthTargetsAsync(new(now.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1)), token);
            Assert.HasCount(2, events.Items);
            Assert.IsTrue(events.Items.All(x => x.HealthTarget?.ServiceId == service.Id));
            HealthTargetChanged? change = events.Items.Single(x => x.HealthTarget?.Action == HealthTargetAction.Updated).HealthTarget!;
            Assert.AreEqual(30, change.Previous!.IntervalSeconds);
            Assert.AreEqual(60, change.Current.IntervalSeconds);
            Assert.AreEqual(oldVersion, change.PreviousVersion);
            Assert.AreEqual(updated.Target!.Version, change.CurrentVersion);
            Assert.IsFalse(change.EndpointChanged);
            HealthTargetResult? disabled = await administration.UpdateAsync(created.Target.Id,
                input with { IntervalSeconds = 60, Enabled = false, Version = updated.Target.Version }, actor, token);
            Assert.AreEqual(HealthTargetStatus.Saved, disabled.Status);
            await using (ServiceObservabilityDbContext db = new(serviceOptions))
                Assert.AreEqual((byte)4, (await db.HealthStateIntervals.SingleAsync(x => x.TargetId == created.Target.Id && x.EndedAt == null, token)).State);
            HealthTargetResult enabled = await administration.UpdateAsync(created.Target.Id,
                input with { IntervalSeconds = 60, Enabled = true, Version = disabled.Target!.Version }, actor, token);
            Assert.AreEqual(HealthTargetStatus.Saved, enabled.Status);
            await using (ServiceObservabilityDbContext db = new(serviceOptions))
                Assert.AreEqual((byte)0, (await db.HealthStateIntervals.SingleAsync(x => x.TargetId == created.Target.Id && x.EndedAt == null, token)).State);
            await using (ServiceObservabilityDbContext db = new(serviceOptions))
            {
                (await db.Services.SingleAsync(token)).Revoke(DateTimeOffset.UtcNow);
                await db.SaveChangesAsync(token);
            }
            HealthTargetResult unavailable = await administration.UpdateAsync(created.Target.Id,
                input with { Version = updated.Target!.Version }, actor, token);
            Assert.AreEqual(HealthTargetStatus.Unavailable, unavailable.Status);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task Update_AfterPolicyChange_PreservesUnknownGap() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DbContextOptions<OperationsDbContext> operations = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            DateTimeOffset observed = DateTimeOffset.UtcNow.AddSeconds(-100);
            DateTimeOffset changed = observed.AddSeconds(10);
            MonitoredService service = new(new ServiceCandidate(false, "orders", "prod", "Orders", observed), observed);
            HealthTarget target = new(service.Id, null, "http://127.0.0.1/health", 30, 5, 3, 2, observed);
            target.SetEnabled(true, observed);
            HealthNetworkPolicy policy = new(["127.0.0.0/8"], observed);
            HealthSchedule schedule = new(target.Id, true, observed);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Services.Add(service); db.HealthTargets.Add(target);
                db.HealthSchedules.Add(schedule); db.HealthNetworkPolicies.Add(policy);
                db.HealthStateIntervals.Add(new HealthStateInterval(target.Id, 1, 1, observed));
                await db.SaveChangesAsync(token);
                schedule.SetEvaluation(1, observed, 1, 2, observed, observed);
                schedule.SetVersions(service.Version, null, target.Version, policy.Version);
                db.HealthObservations.Add(new HealthObservation(target.Id, 1, policy.Generation, service.Version, null, target.Version, policy.Version, HealthObservationKind.Healthy, observed, observed));
                policy.ReplaceNetworks([], changed);
                db.HealthNetworkRevisions.Add(new HealthNetworkRevision(policy, Guid.CreateVersion7(), changed));
                await db.SaveChangesAsync(token);
            }
            HealthTargetAdministration administration = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options),
                TimeProvider.System, new OperationAuditWriter());
            HealthTargetResult result = await administration.UpdateAsync(target.Id, new HealthTargetInput(target.Endpoint, 60, 5, 3, 2, true,
                Convert.ToBase64String(target.Version)), Guid.CreateVersion7(), token);
            Assert.AreEqual(HealthTargetStatus.Saved, result.Status);
            await using ServiceObservabilityDbContext verify = new(options);
            HealthStateInterval[] intervals = await verify.HealthStateIntervals.OrderBy(x => x.RowId).ToArrayAsync(token);
            Assert.HasCount(3, intervals);
            Assert.AreEqual(changed, intervals[0].EndedAt);
            Assert.AreEqual(changed, intervals[1].StartedAt);
            Assert.AreEqual(intervals[1].EndedAt, intervals[2].StartedAt);
            Assert.AreEqual((byte)0, intervals[1].State);
            Assert.AreEqual((byte)0, intervals[2].State);
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task ConcurrentCreates_CannotExceedPerServiceLimit() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> serviceOptions = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DbContextOptions<OperationsDbContext> operationOptions = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            MonitoredService service = new(new ServiceCandidate(false, "orders", "prod", "Orders", now), now);
            await using (ServiceObservabilityDbContext db = new(serviceOptions))
            {
                db.Services.Add(service);
                db.HealthTargets.AddRange(Enumerable.Range(0, HealthTargetAdministration.MaxTargetsPerService - 1)
                    .Select(i => new HealthTarget(service.Id, null, $"https://example.test/{i}", 30, 5, 3, 2, now)));
                await db.SaveChangesAsync(token);
            }
            HealthTargetAdministration admin = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(serviceOptions),
                TimeProvider.System, new OperationAuditWriter());
            HealthTargetInput input = new("https://example.test/health", 30, 5, 3, 2, true, "");
            Guid actor = Guid.CreateVersion7();
            HealthTargetResult[] results = await Task.WhenAll(admin.CreateAsync(new(service.Id, null, input), actor, token),
                admin.CreateAsync(new(service.Id, null, input), actor, token));
            Assert.ContainsSingle(x => x.Status == HealthTargetStatus.Saved, results);
            Assert.ContainsSingle(x => x.Status == HealthTargetStatus.LimitReached, results);
            await using ServiceObservabilityDbContext check = new(serviceOptions);
            Assert.AreEqual(HealthTargetAdministration.MaxTargetsPerService, await check.HealthTargets.CountAsync(token));
        }, context.CancellationToken);

    private sealed class FailingAudit : IOperationAuditWriter<OperationAudit>
    {
        public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken cancellationToken) =>
            Task.FromException(new InvalidOperationException("Simulated audit failure"));
    }
}
