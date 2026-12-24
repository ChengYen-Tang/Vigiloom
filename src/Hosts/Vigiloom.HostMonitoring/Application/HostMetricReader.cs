using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

/// <summary>Reads retained metrics from the independent host database.</summary>
public sealed class HostMetricReader(IDbContextFactory<HostMonitoringDbContext> contexts, TimeProvider clock)
{
    public async Task<HostMetricPage?> GetAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, string? cursor, AgentMetricKind? kind, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        return await new HostMetricHistoryCore(db, db.InboxStates.AsNoTracking().Where(x => x.DeviceId == deviceId).Select(x => x.Id), clock)
            .GetAsync(deviceId, from, until, cursor, kind, token);
    }

    public async Task<HostMetricValue[]> GetPerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token)
    {
        from = from.ToUniversalTime();
        until = until.ToUniversalTime();
        TimeSpan retention = TimeSpan.FromHours(HostMetricRetention.Hours);
        if (deviceId == Guid.Empty || until <= from || until - from > retention)
            throw new ArgumentException("Invalid metric time range.");
        DateTimeOffset cutoff = clock.GetUtcNow() - retention;
        if (until <= cutoff) return [];
        if (from < cutoff) from = cutoff;

        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Guid> agents = db.InboxStates.AsNoTracking().Where(state => state.DeviceId == deviceId).Select(state => state.Id);
        IQueryable<HostMetric> samples = db.HostMetrics.AsNoTracking()
            .Where(sample => agents.Contains(sample.AgentId) && sample.OccurredAt >= from && sample.OccurredAt < until);

        // One volume snapshot can span more than a history page.
        IQueryable<HostMetric> volumes =
            from sample in samples
            join latest in Latest(AgentMetricKind.VolumeTotalBytes, 1)
                on new { sample.AgentId, sample.OccurredAt } equals new { latest.AgentId, latest.OccurredAt }
            where sample.Kind == AgentMetricKind.VolumeTotalBytes || sample.Kind == AgentMetricKind.VolumeAvailableBytes
            select sample;

        // Only the newest registration can be matched with the device's current adapter inventory.
        IQueryable<Guid> currentAgent = db.InboxStates.Where(state => state.DeviceId == deviceId)
            .OrderByDescending(state => state.DeviceGeneration).Select(state => state.Id).Take(1);
        IQueryable<HostMetric> network = samples.Where(sample => currentAgent.Contains(sample.AgentId) &&
            sample.Source == "system.network" && sample.Dimension != null &&
            (sample.Kind == AgentMetricKind.NetworkReceivedBytesPerSecond || sample.Kind == AgentMetricKind.NetworkSentBytesPerSecond ||
             sample.Kind == AgentMetricKind.NetworkReceivedErrorsPerSecond || sample.Kind == AgentMetricKind.NetworkSentErrorsPerSecond));
        IQueryable<HostMetric> networkSnapshot =
            from sample in network
            join latest in network.OrderByDescending(item => item.OccurredAt).ThenByDescending(item => item.RowId).Take(1)
                on new { sample.AgentId, sample.OccurredAt } equals new { latest.AgentId, latest.OccurredAt }
            select sample;

        return await Latest(AgentMetricKind.CpuTotalPercent)
            .Concat(Latest(AgentMetricKind.MemoryTotalBytes))
            .Concat(Latest(AgentMetricKind.MemoryAvailableBytes))
            .Concat(volumes)
            .Concat(networkSnapshot)
            .OrderByDescending(sample => sample.OccurredAt).ThenByDescending(sample => sample.RowId)
            .Select(sample => new HostMetricValue(sample.OccurredAt, sample.ReceivedAt, sample.Kind, sample.Source, sample.Dimension, sample.Value)
            {
                AgentId = sample.AgentId
            }).ToArrayAsync(token);

        IQueryable<HostMetric> Latest(AgentMetricKind kind, int count = HostMetricHistoryCore.PageSize) => samples.Where(sample => sample.Kind == kind)
            .OrderByDescending(sample => sample.OccurredAt).ThenByDescending(sample => sample.RowId).Take(count);
    }

    public async Task<HostMetricSeriesPage?> GetSeriesAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, AgentMetricKind kind, int page, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        return await new HostMetricHistoryCore(db, db.InboxStates.AsNoTracking().Where(x => x.DeviceId == deviceId).Select(x => x.Id), clock)
            .GetSeriesAsync(deviceId, from, until, kind, page, token);
    }

    public async Task<HostMetricAggregate?> AggregateAsync(Guid deviceId, Guid agentId, DateTimeOffset from, DateTimeOffset until,
        AgentMetricKind kind, string source, string? dimension, int bucketSeconds, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        return await new HostMetricHistoryCore(db, db.InboxStates.AsNoTracking().Where(x => x.DeviceId == deviceId).Select(x => x.Id), clock)
            .AggregateAsync(deviceId, agentId, from, until, kind, source, dimension, bucketSeconds, token);
    }
}
