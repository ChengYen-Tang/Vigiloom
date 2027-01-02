using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Contracts.Operations;
using Vigiloom.HostMonitoring.Domain.Diagnostics;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application.Diagnostics;

internal sealed class WatchdogManagement(IDbContextFactory<HostMonitoringDbContext> contexts,
    IOperationAuditWriter<OperationAudit> audit, DiagnosticVolume volume, TimeProvider clock)
{
    public async Task<WatchdogView?> GetAsync(Guid device, Guid agent, int page, CancellationToken token)
    {
        const int size = 10;
        if (page is < 1 or > int.MaxValue / size) return null;
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        WatchdogState? state = await db.Watchdogs.AsNoTracking()
            .SingleOrDefaultAsync(s => s.AgentId == agent && s.DeviceId == device, token);
        if (state is null) return null;
        DateTimeOffset cutoff = clock.GetUtcNow().AddDays(-DiagnosticLimits.RetentionDays);
        IQueryable<Incident> active = db.Incidents.AsNoTracking().Where(i => i.FirstAt > cutoff);
        IncidentView[] incidents = await active.Where(i => i.DeviceId == device && i.AgentId == agent)
            .OrderByDescending(i => i.LastAt).ThenByDescending(i => i.RowId).Skip((page - 1) * size).Take(size + 1)
            .Select(i => new IncidentView(i.Id, i.FirstAt, i.LastAt, i.Condition, i.Manual, i.Occurrences,
                i.Manual ? 1 : active.Where(other => !other.Manual && other.Fingerprint == i.Fingerprint)
                    .Select(other => other.DeviceId).Distinct().Count(), i.PackageBytes, i.SummaryOnly)).ToArrayAsync(token);
        return new(agent, state.ReceivedAt, state.Version, JsonSerializer.Deserialize<ServiceSample>(state.SampleJson)!,
            state.CommandId, state.RequestedAt, state.Restart, state.Succeeded, [.. incidents.Take(size)], incidents.Length > size);
    }

    public async Task<bool> RequestAsync(Guid device, Guid agent, Guid actor, Guid? previous, bool restart, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        if (!await AgentDeviceLock.AcquireReceiptForDeviceAsync(db, agent, device, token)) return false;
        WatchdogState? state = await db.Watchdogs.FindAsync([agent], token);
        DateTimeOffset now = clock.GetUtcNow();
        if (state is null || state.DeviceId != device || state.CommandId != previous || state.ReceivedAt < now.AddMinutes(-3) ||
            state.Succeeded is null && state.RequestedAt >= now.AddMinutes(-10)) return false;
        Guid id = Guid.CreateVersion7();
        state.CommandId = id;
        state.RequestedAt = now;
        state.Restart = restart;
        state.Succeeded = null;
        await db.SaveChangesAsync(token);
        await AuditAsync(db, tx, actor, device, agent, id, restart ? AgentRegistrationAction.RestartRequested :
            AgentRegistrationAction.DiagnosticCollectionRequested, token);
        await tx.CommitAsync(token);
        return true;
    }

    public async Task<byte[]?> DownloadAsync(Guid device, Guid agent, Guid actor, Guid id, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset cutoff = clock.GetUtcNow().AddDays(-DiagnosticLimits.RetentionDays);
        int size = await db.Incidents.Where(i => i.Id == id && i.DeviceId == device && i.AgentId == agent && i.FirstAt > cutoff)
            .Select(i => i.PackageBytes).SingleOrDefaultAsync(token);
        if (size is <= 0 or > DiagnosticLimits.PackageBytes) return null;
        byte[] content = new byte[size];
        try
        {
            await using FileStream input = new(volume.FilePath(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                65536, FileOptions.Asynchronous);
            if (input.Length != size) return null;
            await input.ReadExactlyAsync(content, token);
        }
        catch (FileNotFoundException) { return null; }
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        if (!await AgentDeviceLock.AcquireReceiptForDeviceAsync(db, agent, device, token)) return null;
        await AuditAsync(db, tx, actor, device, agent, id, AgentRegistrationAction.DiagnosticDownloaded, token);
        await tx.CommitAsync(token);
        return content;
    }

    private Task AuditAsync(HostMonitoringDbContext db, IDbContextTransaction tx, Guid actor, Guid device, Guid agent,
        Guid id, AgentRegistrationAction action, CancellationToken token) =>
        audit.AppendAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), new OperationAudit(actor, device,
            clock.GetUtcNow(), new AgentRegistrationRecorded(action, agent, false) { DiagnosticId = id }), token);
}
