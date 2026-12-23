using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Services;
using Vigiloom.Operations.Application;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Application.Telemetry.Retention;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Health;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Tests.Fixtures;

namespace Vigiloom.Observability.Tests.Health;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class HealthRetentionTests(TestContext context)
{
    [TestMethod]
    public Task HistoryPaginatesTiedChecksAndExcludesOtherServicesAndWindowEnd() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>()
                .UseSqlServer(database.ConnectionString).Options;
            DateTimeOffset start = DateTimeOffset.UtcNow.AddHours(-1);
            DateTimeOffset end = start.AddHours(1);
            MonitoredService service = new(new ServiceCandidate(false, "orders", "prod", "Orders", start), start);
            MonitoredService other = new(new ServiceCandidate(false, "billing", "prod", "Billing", start), start);
            HealthTarget target = new(service.Id, null, "http://127.0.0.1/health", 30, 5, 3, 2, start);
            HealthTarget unrelated = new(other.Id, null, "http://127.0.0.1/health", 30, 5, 3, 2, start);
            HealthObservation Check(Guid id, int generation, DateTimeOffset at) => new(id, generation, 1,
                new byte[8], null, new byte[8], new byte[8], HealthObservationKind.Healthy, at, at.AddSeconds(generation));
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Services.AddRange(service, other);
                db.HealthTargets.AddRange(target, unrelated);
                db.HealthObservations.AddRange(Enumerable.Range(1, 51).Select(n => Check(target.Id, n, start)));
                db.HealthObservations.AddRange(Check(target.Id, 52, end), Check(unrelated.Id, 1, start.AddMinutes(1)));
                await db.SaveChangesAsync(token);
            }
            HealthObservationReader reader = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            HealthObservationPage first = await reader.HistoryAsync(service.Id, start, end, 1, token);
            HealthObservationPage last = await reader.HistoryAsync(service.Id, start, end, 2, token);
            Assert.IsTrue(first.HasMore);
            Assert.HasCount(50, first.Items);
            Assert.IsFalse(last.HasMore);
            Assert.HasCount(1, last.Items);
            Assert.HasCount(51, first.Items.Concat(last.Items).Select(x => x.ReceivedAt).ToHashSet());
            Assert.IsTrue(first.Items.Concat(last.Items).All(x => x.TargetId == target.Id && x.ObservedAt == start));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task CleanupKeepsCurrentEvidenceAndIntervalsCrossingCutoff() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset last = now.AddDays(-400);
            MonitoredService service = new(new ServiceCandidate(false, "orders", "prod", "Orders", now.AddDays(-500)), now.AddDays(-500));
            HealthTarget target = new(service.Id, null, "http://127.0.0.1/health", 30, 5, 3, 2, now.AddDays(-500));
            HealthNetworkPolicy network = new(["127.0.0.1"], now.AddDays(-500));
            DateTimeOffset changed = now.AddDays(-399);
            network.ReplaceNetworks(["127.0.0.1"], changed);
            HealthSchedule schedule = new(target.Id, true, now);
            schedule.SetEvaluation(0, null, 0, 0, null, last);
            HealthStateInterval expired = new(target.Id, 1, 1, now.AddDays(-450));
            expired.Close(now.AddDays(-440));
            HealthStateInterval crossing = new(target.Id, 0, 0, now.AddDays(-370));
            crossing.Close(now.AddDays(-360));
            HealthStateInterval open = new(target.Id, 0, 0, now.AddDays(-350));
            HealthObservation Observation(long generation, DateTimeOffset at) => new(target.Id, generation, 1,
                new byte[8], null, new byte[8], new byte[8], HealthObservationKind.Healthy, at, at);
            await using (ServiceObservabilityDbContext setup = new(options))
            {
                await setup.Database.MigrateAsync(token);
                setup.Services.Add(service); setup.HealthTargets.Add(target); setup.HealthSchedules.Add(schedule);
                setup.HealthNetworkPolicies.Add(network); setup.HealthNetworkRevisions.Add(new HealthNetworkRevision(network, Guid.CreateVersion7(), changed));
                setup.HealthObservations.AddRange(Observation(1, now.AddDays(-410)), Observation(2, last));
                setup.HealthStateIntervals.AddRange(expired, crossing, open);
                await setup.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            TelemetryRetentionSettings settings = new(factory, new OperationAuditWriter(), new EphemeralDataProtectionProvider(), new EmptyApplicationLogCounter());
            TelemetryRetentionSnapshot initial = await settings.GetAsync(token);
            TelemetryRetentionPreview? preview = await settings.PreviewAsync(new(initial.LogDays, initial.TraceDays, initial.Version), Guid.CreateVersion7(), token);
            Assert.IsNotNull(preview);
            Assert.AreEqual(1L, preview.HealthObservations); Assert.AreEqual(1L, preview.HealthIntervals);
            TelemetryRetentionCleanup cleanup = new(factory);
            Assert.AreEqual((1L, 1L), await cleanup.RunHealthAsync(token));
            Assert.AreEqual((0L, 0L), await cleanup.RunHealthAsync(token));
            await using (ServiceObservabilityDbContext verify = new(options))
            {
                Assert.AreEqual(last, (await verify.HealthObservations.SingleAsync(token)).ObservedAt);
                HealthStateInterval[] intervals = await verify.HealthStateIntervals.OrderBy(x => x.StartedAt).ToArrayAsync(token);
                Assert.HasCount(2, intervals);
                Assert.AreEqual(crossing.StartedAt, intervals[0].StartedAt);
                Assert.IsNull(intervals[1].EndedAt);
                Assert.AreEqual(changed, await HealthStore.PolicyBoundaryAsync(verify, target.Id, network.Id, network.Generation, last, token));
            }
            ServiceHealthHistory? history = await new HealthHistoryReader(factory).ReadAsync(service.Id, now.AddDays(-450), now.AddDays(-440), token);
            Assert.IsNotNull(history);
            Assert.AreEqual(0d, history.Coverage);
            Assert.IsNull(history.Availability);
            Assert.IsTrue(history.Intervals.All(x => x.State == ServiceHealthState.Unknown));
        }, context.CancellationToken);

    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task HistoryRetriesWhenCleanupChangesItsIntervals() =>
        ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset start = now.AddDays(-400);
            MonitoredService service = new(new ServiceCandidate(false, "orders", "prod", "Orders", start), start);
            HealthTarget target = new(service.Id, null, "http://127.0.0.1/health", 30, 5, 3, 2, start);
            HealthStateInterval interval = new(target.Id, 1, 1, start);
            interval.Close(start.AddMinutes(1));
            await using (ServiceObservabilityDbContext setup = new(options))
            {
                await setup.Database.MigrateAsync(token);
                setup.Services.Add(service); setup.HealthTargets.Add(target); setup.HealthStateIntervals.Add(interval);
                await setup.SaveChangesAsync(token);
            }
            PooledDbContextFactory<ServiceObservabilityDbContext> factory = new(options);
            await TelemetryRetentionSettings.EnsureAsync(factory, token);
            IntervalReadBarrier barrier = new();
            DbContextOptions<ServiceObservabilityDbContext> readOptions = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).AddInterceptors(barrier).Options;
            HealthHistoryReader reader = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(readOptions));
            Task<ServiceHealthHistory?> read = reader.ReadAsync(service.Id, start, start.AddMinutes(1), token);
            Exception? failure = null;
            try
            {
                await barrier.Reached.Task.WaitAsync(token);
                Assert.AreEqual((0L, 1L), await new TelemetryRetentionCleanup(factory).RunHealthAsync(token));
                barrier.Release.TrySetResult();
                ServiceHealthHistory? result = await read;
                Assert.IsNotNull(result);
                Assert.IsGreaterThanOrEqualTo(2, barrier.Count);
                Assert.AreEqual(0d, result.Coverage);
                Assert.IsTrue(result.Intervals.All(x => x.State == ServiceHealthState.Unknown));
            }
            catch (Exception ex) { failure = ex; throw; }
            finally
            {
                barrier.Release.TrySetResult();
                try { await read; } catch when (failure is not null) { }
            }
        }, context.CancellationToken);
}
