using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.HostMonitoring.Application;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Esxi;

internal sealed class EsxiStore(IDbContextFactory<HostMonitoringDbContext> contexts, TimeProvider clock)
{
    internal async Task<HashSet<Guid>> DueAsync(EsxiTarget[] targets, CancellationToken token)
    {
        HashSet<Guid> ids = targets.Select(target => target.DeviceId).ToHashSet();
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        Guid[] busy = await db.EsxiStates.Where(state => ids.Contains(state.DeviceId) && state.DueAt > DateTimeOffset.UtcNow)
            .Select(state => state.DeviceId).ToArrayAsync(token);
        ids.ExceptWith(busy);
        return ids;
    }

    // Acquire in a short transaction. Never hold a SQL connection across a network poll.
    internal async Task<Guid?> ClaimAsync(Guid deviceId, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        if (await HostDeviceDeletion.IsDeletedAsync(db, deviceId, token)) return null;
        Guid lease = Guid.CreateVersion7();
        int changed = await db.Database.ExecuteSqlAsync($"""
            DECLARE @now datetimeoffset = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00');
            IF NOT EXISTS (SELECT 1 FROM agent.EsxiStates WITH (UPDLOCK, HOLDLOCK) WHERE DeviceId={deviceId})
                INSERT agent.EsxiStates(DeviceId, Lease, DueAt, Status)
                VALUES ({deviceId}, {lease}, DATEADD(second, 60, @now), 0);
            ELSE
                UPDATE agent.EsxiStates SET Lease={lease}, DueAt=DATEADD(second, 60, @now)
                WHERE DeviceId={deviceId} AND DueAt<=@now;
            """, token);
        await tx.CommitAsync(token);
        return changed == 1 ? lease : null;
    }

    internal async Task<bool> SaveAsync(Guid deviceId, Guid lease, EsxiStatus status, HostSnapshot? snapshot,
        EsxiDiagnostics? diagnostics, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        EsxiState? state = await db.EsxiStates.FromSql($"""
            SELECT * FROM agent.EsxiStates WITH (UPDLOCK)
            WHERE DeviceId={deviceId} AND Lease={lease} AND DueAt>SYSUTCDATETIME()
            """).SingleOrDefaultAsync(token);
        if (state is null) return false;
        state.Lease = null;
        state.CheckedAt = clock.GetUtcNow();
        state.Status = status;
        if (snapshot is not null)
        {
            EsxiSample sample = snapshot.Sample;
            if (state.ObservedAt >= sample.Time) return false;
            state.ObservedAt = sample.Time;
            state.Inventory = JsonSerializer.SerializeToUtf8Bytes(snapshot.Inventory);
            if (snapshot.Machines is not null)
            {
                state.MachinesAt = sample.Time;
                state.Machines = JsonSerializer.SerializeToUtf8Bytes(snapshot.Machines);
            }
            if (diagnostics is not null)
                state.Diagnostics = JsonSerializer.SerializeToUtf8Bytes(diagnostics);
            db.EsxiReadings.Add(new()
            {
                DeviceId = deviceId, OccurredAt = sample.Time, CpuPercent = sample.CpuPercent,
                MemoryUsedBytes = sample.MemoryUsedBytes,
                Traffic = sample.Traffic.Length == 0 ? null : JsonSerializer.SerializeToUtf8Bytes(sample.Traffic)
            });
        }
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return true;
    }

    internal async Task<EsxiOverview?> ReadAsync(Guid deviceId, bool machines, bool logs, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        EsxiState? state = await db.EsxiStates.AsNoTracking().Where(x => x.DeviceId == deviceId)
            .Select(x => new EsxiState
            {
                Status = x.Status, CheckedAt = x.CheckedAt, ObservedAt = x.ObservedAt,
                Inventory = x.Inventory, MachinesAt = x.MachinesAt, Machines = machines ? x.Machines : null,
                Diagnostics = logs ? x.Diagnostics : null
            }).SingleOrDefaultAsync(token);
        return state is null ? null : new(state.Status, state.CheckedAt, state.ObservedAt, Decode<EsxiInventory>(state.Inventory),
            state.MachinesAt, Decode<VirtualMachine[]>(state.Machines), Decode<EsxiDiagnostics>(state.Diagnostics));
    }

    internal async Task<EsxiSample[]> PerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token)
    {
        DateTimeOffset cutoff = clock.GetUtcNow().AddHours(-HostMetricRetention.Hours);
        if (from < cutoff) from = cutoff;
        if (until <= from) return [];
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        EsxiReading[] samples = await db.EsxiReadings.AsNoTracking().Where(row => row.DeviceId == deviceId &&
            row.OccurredAt >= from && row.OccurredAt < until).OrderBy(row => row.OccurredAt).ToArrayAsync(token);
        return Array.ConvertAll(samples, row => new EsxiSample(row.OccurredAt, row.CpuPercent, row.MemoryUsedBytes,
            Decode<EsxiTraffic[]>(row.Traffic) ?? []));
    }

    private static T? Decode<T>(byte[]? data) where T : class =>
        data is null ? null : JsonSerializer.Deserialize<T>(data);

    internal static async Task RetainAsync(HostMonitoringDbContext db, CancellationToken token)
    {
        int removed;
        do
        {
            removed = await db.Database.ExecuteSqlAsync($"""
                DELETE TOP (1000) FROM agent.EsxiReadings
                WHERE OccurredAt < DATEADD(hour, {-HostMetricRetention.Hours}, SYSUTCDATETIME());
                """, token);
        } while (removed == 1000);
    }
}
