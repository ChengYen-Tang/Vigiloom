using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.Capacity;

internal sealed class Hosts(string connection, int count, AgentTraffic? traffic, int lanes)
{
    private readonly PooledDbContextFactory<HostMonitoringDbContext> contexts = new(
        new DbContextOptionsBuilder<HostMonitoringDbContext>().UseSqlServer(connection,
            sql => sql.UseCompatibilityLevel(150).MigrationsHistoryTable(HostMonitoringDbContext.MigrationHistory, "agent")).Options);
    private readonly RegisteredAgentIdentity[] identities = traffic?.Identities ?? Enumerable.Range(0, count)
        .Select(_ => new RegisteredAgentIdentity(Guid.CreateVersion7(), Guid.CreateVersion7(), 1)).ToArray();
    private readonly Guid epoch = Guid.CreateVersion7();

    internal IDbContextFactory<HostMonitoringDbContext> Contexts => contexts;

    public async Task InitializeAsync(CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await db.Database.MigrateAsync(token);
        await HostMonitoringDataMigration.InitializeFreshAsync(contexts, token);
        traffic?.Start();
        HostHeartbeat heartbeat = new(contexts, TimeProvider.System);
        await Burst.RunAsync("session", count, 16, async (index, ct) =>
        {
            if (traffic is not null) await traffic.BeginAsync(index, epoch, ct);
            else if (await heartbeat.BeginSessionAsync(identities[index], new(null, epoch), ct) != AgentIdentityStatus.Success)
                throw new InvalidOperationException("Session rejected.");
        }, token);
    }

    public Task RunAsync(int round, CancellationToken token, Schedule? schedule = null)
    {
        HostHeartbeat heartbeat = new(contexts, TimeProvider.System);
        HostObservationReceiver receiver = new(contexts, TimeProvider.System);
        return Burst.RunAsync("agent", count, lanes, async (index, ct) =>
        {
            RegisteredAgentIdentity identity = identities[index];
            AgentHeartbeatReport report = Report(round + 1);
            if (traffic is not null) await traffic.HeartbeatAsync(index, report, ct);
            else if (await heartbeat.RecordAsync(identity, report, ct) != AgentIdentityStatus.Success)
                throw new InvalidOperationException("Heartbeat rejected.");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            byte[] batch = AgentMetricBatchCodec.Serialize(new AgentMetricBatch(AgentMetricBatchCodec.SchemaVersion, Guid.CreateVersion7(), now,
                Enumerable.Range(0, 8).Select(i => new AgentMetricPoint(Guid.CreateVersion7(), now.AddSeconds(-i),
                    AgentMetricKind.CpuTotalPercent, "cpu", null, 42)).ToArray()));
            schedule?.RecordMetricBatch(batch.Length);
            if (traffic is not null)
            {
                await traffic.UploadAsync(index, batch, ct);
                await traffic.UploadAsync(index, batch, ct);
                return;
            }
            if (await receiver.ReceiveAsync(identity, batch, ct) != BatchReceiptStatus.Accepted ||
                await receiver.ReceiveAsync(identity, batch, ct) != BatchReceiptStatus.AlreadyAccepted)
                throw new InvalidOperationException("Agent receipt or replay mismatch.");
        }, token, schedule, round);
    }

    public async Task VerifyRevocationAsync(ResourceProbe resources, int rounds, CancellationToken token)
    {
        if (traffic is null) throw new InvalidOperationException("Missing HTTP transport.");
        await resources.RevokeAsync(identities[0].AgentId, token);
        await traffic.ExpectUnauthorizedAsync(new(1, epoch, rounds + 1, null), token);
        await VerifyAsync(rounds - 1, token);
    }

    public AgentHeartbeatReport Report(int sequence) => new(1, epoch, sequence, null);

    public async Task VerifyHeartbeatsAsync(int sequence, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        HashSet<Guid> expected = identities.Select(identity => identity.AgentId).ToHashSet();
        Guid[] current = await db.AgentStatuses.Where(status => status.QueueReportEpoch == epoch &&
            status.QueueReportSequence == sequence && status.LastHeartbeatAt != null).Select(status => status.Id).ToArrayAsync(token);
        if (!expected.SetEquals(current))
            throw new InvalidOperationException("Agent heartbeat sequence mismatch.");
    }

    public async Task VerifyAsync(int round, CancellationToken token)
    {
        int sequence = round + 1;
        await VerifyHeartbeatsAsync(sequence, token);
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        HashSet<Guid> expected = identities.Select(identity => identity.AgentId).ToHashSet();
        Guid[] receipts = await db.ReceivedBatches.GroupBy(batch => batch.AgentId)
            .Where(group => group.Count() == sequence).Select(group => group.Key).ToArrayAsync(token);
        Guid[] metrics = await db.HostMetrics.GroupBy(metric => metric.AgentId)
            .Where(group => group.Count() == sequence * 8).Select(group => group.Key).ToArrayAsync(token);
        if (!expected.SetEquals(receipts) || !expected.SetEquals(metrics) ||
            await db.ReceivedBatches.CountAsync(token) != count * sequence || await db.HostMetrics.CountAsync(token) != count * sequence * 8)
            throw new InvalidOperationException("Unexpected per-Agent receipt or metric count.");
    }
}
