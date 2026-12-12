using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Observability.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ReceptionOverviewTests(TestContext context)
{
    [TestMethod]
    [Timeout(120000, CooperativeCancellation = true)]
    public Task LatestPersistedSignalIsGroupedBySourceAndNotEventTime() =>
        Fixtures.ReusableServiceDatabase.ExecuteAsync(async (database, token) =>
        {
            DbContextOptions<ServiceObservabilityDbContext> options = new DbContextOptionsBuilder<ServiceObservabilityDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "service")).Options;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            ServiceSource sourceA = new("same name", new byte[32], now);
            ServiceSource sourceB = new("same name", new byte[32], now);
            sourceB.Revoke(now);
            MonitoredService? first = new(new ServiceCandidate(sourceA.Id, "one", "prod", "One", now), now);
            MonitoredService? second = new(new ServiceCandidate(sourceA.Id, "two", "prod", "Two", now), now);
            MonitoredService third = new(new ServiceCandidate(sourceB.Id, "three", "prod", "Three", now), now);
            await using (ServiceObservabilityDbContext db = new(options))
            {
                db.Sources.AddRange(sourceA, sourceB); db.Services.AddRange(first, second, third);
                static LogContext Shared(Guid service) => new() { ServiceId = service, ResourcePayload = [], ScopePayload = [], ResourceSchemaUrl = "", ScopeSchemaUrl = "" };
                db.LogRecords.AddRange(
                    new LogRecord { ServiceId = first.Id, Context = Shared(first.Id), OccurredAt = now, ReceivedAt = now.AddMinutes(-10), RecordPayload = [] },
                    new LogRecord { ServiceId = second.Id, Context = Shared(second.Id), OccurredAt = now.AddDays(-1), ReceivedAt = now.AddMinutes(-1), RecordPayload = [] },
                    new LogRecord { ServiceId = third.Id, Context = Shared(third.Id), OccurredAt = now, ReceivedAt = now.AddMinutes(-3), RecordPayload = [] });
                await db.SaveChangesAsync(token);
            }
            ReceptionOverview overview = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options));
            IReadOnlyList<Contracts.Services.SourceReceptionSummary> rows = await overview.ListAsync(1, token);
            Assert.HasCount(2, rows);
            Contracts.Services.SourceReceptionSummary active = rows.Single(x => x.SourceId == sourceA.Id);
            Contracts.Services.SourceReceptionSummary revoked = rows.Single(x => x.SourceId == sourceB.Id);
            Assert.AreEqual(now.AddMinutes(-1), active.LastLogAt);
            Assert.IsNull(active.LastMetricAt); Assert.IsNull(active.LastTraceAt);
            Assert.AreEqual(now.AddMinutes(-3), revoked.LastLogAt);
            Assert.IsNotNull(revoked.RevokedAt);
            ReceptionOverview remote = new(new PooledDbContextFactory<ServiceObservabilityDbContext>(options),
                new RemoteLogTimes(new Dictionary<Guid, DateTimeOffset> { [first.Id] = now.AddMinutes(-4), [second.Id] = now }));
            IReadOnlyList<Contracts.Services.SourceReceptionSummary> remoteRows = await remote.ListAsync(1, token);
            Assert.AreEqual(now, remoteRows.Single(x => x.SourceId == sourceA.Id).LastLogAt);
            Assert.IsNull(remoteRows.Single(x => x.SourceId == sourceB.Id).LastLogAt);

            Guid missing = Guid.CreateVersion7();
            IReadOnlyDictionary<Guid, DateTimeOffset?> latest = await remote.LatestByServiceAsync(
                [first.Id, second.Id, third.Id, missing], token);
            Assert.HasCount(3, latest);
            Assert.AreEqual(now.AddMinutes(-4), latest[first.Id]);
            Assert.AreEqual(now, latest[second.Id]);
            Assert.IsNull(latest[third.Id]);
            Assert.IsFalse(latest.ContainsKey(missing));
            Assert.AreEqual(now.AddMinutes(-3), (await overview.LatestByServiceAsync([third.Id], token))[third.Id]);
        }, context.CancellationToken);
    private sealed class RemoteLogTimes(IReadOnlyDictionary<Guid, DateTimeOffset> times) : IReceptionLogTimes
    {
        public Task<IReadOnlyDictionary<Guid, DateTimeOffset>> GetAsync(IReadOnlyList<Guid> serviceIds, CancellationToken token) => Task.FromResult(times);
    }

}
