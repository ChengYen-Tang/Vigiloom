using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Workspace;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application.HostMetrics;

public sealed class HostLoadReader(IDbContextFactory<HostMonitoringDbContext> contexts)
{
    public async Task<HostLoad[]> ReadAsync(MonitoringChangeQuery query, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<HostInboxState> agents = db.InboxStates.AsNoTracking().Where(a => query.Ids.Contains(a.Id));
        IQueryable<HostMetric> samples = db.HostMetrics.AsNoTracking()
            .Where(m => m.OccurredAt >= query.From && m.OccurredAt < query.Until);

        // Seek by (AgentId, Kind, OccurredAt). Keep every mount at the latest volume sample.
        IQueryable<Sample> Latest(AgentMetricKind kind, AgentMetricKind paired) =>
            from agent in agents
            let at = samples.Where(m => m.AgentId == agent.Id && m.Kind == kind)
                .OrderByDescending(m => m.OccurredAt).Select(m => (DateTimeOffset?)m.OccurredAt).FirstOrDefault()
            from sample in samples
            where sample.AgentId == agent.Id && (sample.Kind == kind || sample.Kind == paired) && sample.OccurredAt == at
            select new Sample
            {
                DeviceId = agent.DeviceId, Kind = sample.Kind, Source = sample.Source, Dimension = sample.Dimension,
                At = sample.OccurredAt, Value = sample.Value, RowId = sample.RowId
            };

        Sample[] rows = await Latest(AgentMetricKind.CpuTotalPercent, AgentMetricKind.CpuTotalPercent)
            .Concat(Latest(AgentMetricKind.MemoryTotalBytes, AgentMetricKind.MemoryAvailableBytes))
            .Concat(Latest(AgentMetricKind.VolumeTotalBytes, AgentMetricKind.VolumeAvailableBytes))
            .ToArrayAsync(token);
        return rows.GroupBy(row => row.DeviceId).Select(Summarize)
            .Where(load => load.Cpu.HasValue || load.Memory.HasValue || load.Disk.HasValue).ToArray();
    }

    private static HostLoad Summarize(IGrouping<Guid, Sample> rows)
    {
        Sample? cpu = rows.Where(m => m.Kind == AgentMetricKind.CpuTotalPercent && m.Value is >= 0 and <= 100)
            .MaxBy(m => m.RowId);
        Dictionary<(string, string?, AgentMetricKind), Sample> available = [];
        foreach (Sample row in rows)
        {
            if (row.Kind is not (AgentMetricKind.MemoryAvailableBytes or AgentMetricKind.VolumeAvailableBytes)) continue;
            (string, string?, AgentMetricKind) key = (row.Source, row.Dimension, row.Kind);
            if (!available.TryGetValue(key, out Sample? previous) || previous.RowId < row.RowId) available[key] = row;
        }
        double? memory = null, disk = null;
        Sample? ram = null, volume = null;
        foreach (Sample total in rows)
        {
            if (total.Value <= 0 || total.Kind is not (AgentMetricKind.MemoryTotalBytes or AgentMetricKind.VolumeTotalBytes)) continue;
            bool isRam = total.Kind == AgentMetricKind.MemoryTotalBytes;
            AgentMetricKind kind = isRam ? AgentMetricKind.MemoryAvailableBytes : AgentMetricKind.VolumeAvailableBytes;
            if (!available.TryGetValue((total.Source, total.Dimension, kind), out Sample? free) ||
                free.At != total.At || free.Value < 0 || free.Value > total.Value) continue;
            double used = (1 - free.Value / total.Value) * 100;
            if (isRam && (ram is null || ram.RowId < total.RowId)) (memory, ram) = (used, total);
            if (!isRam && (disk is null || used > disk || used == disk && free.Value < volume!.Value))
                (disk, volume) = (used, free);
        }
        return new(rows.Key, cpu?.Value, cpu?.At, memory, ram?.At, disk, volume?.At, volume?.Dimension, volume?.Value);
    }

    private sealed class Sample
    {
        public Guid DeviceId { get; init; }
        public AgentMetricKind Kind { get; init; }
        public required string Source { get; init; }
        public string? Dimension { get; init; }
        public DateTimeOffset At { get; init; }
        public double Value { get; init; }
        public long RowId { get; init; }
    }
}
