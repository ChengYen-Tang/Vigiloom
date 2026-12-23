using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

public interface IRecordedAgentTargetReader
{
    Task<RecordedAgentUpdateTarget?> GetAsync(Guid agentId, Guid updateId, CancellationToken token);
}

/// <summary>Persists update results for targets owned by Resources.</summary>
public sealed class HostUpdateResults(IDbContextFactory<HostMonitoringDbContext> contexts, IRecordedAgentTargetReader targets, TimeProvider clock)
{
    public async Task<AgentUpdateResultStatus> ReceiveAsync(RegisteredAgentIdentity identity, AgentUpdateResult report, CancellationToken token)
    {
        if (report is null || !report.IsValid()) return AgentUpdateResultStatus.Invalid;
        RecordedAgentUpdateTarget? target = await targets.GetAsync(identity.AgentId, report.UpdateId, token);
        if (target is null || target.PackageId != report.PackageId || target.ManifestSha256 != report.ManifestSha256)
            return AgentUpdateResultStatus.Conflict;
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        if (!await AgentDeviceLock.AcquireReceiptForDeviceAsync(db, identity.AgentId, identity.DeviceId, token))
            return AgentUpdateResultStatus.Conflict;
        AgentUpdateReceipt? existing = await db.UpdateReceipts.AsNoTracking().SingleOrDefaultAsync(x => x.AgentId == identity.AgentId && x.MessageId == report.MessageId, token);
        if (existing is not null) return AgentUpdateResults.Same(existing, report) ? AgentUpdateResultStatus.Success : AgentUpdateResultStatus.Conflict;
        if (await db.UpdateReceipts.AnyAsync(x => x.UpdateId == report.UpdateId && x.Sequence == report.Sequence, token)) return AgentUpdateResultStatus.Conflict;
        db.UpdateReceipts.Add(new AgentUpdateReceipt
        {
            AgentId = identity.AgentId, MessageId = report.MessageId, UpdateId = report.UpdateId, Sequence = report.Sequence,
            Result = report.Result, OccurredAt = report.OccurredAt, ReceivedAt = clock.GetUtcNow().ToUniversalTime(),
            RetryAllowed = report.RetryAllowed, Failure = report.Failure
        });
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return AgentUpdateResultStatus.Success;
    }

    private sealed record HostRuntime(Guid Id, string? RuntimeVersion, string? RuntimeIdentifier, DateTimeOffset? LastHeartbeatAt,
        int HeartbeatSafetyIntervalSeconds, string? RuntimeModuleFailuresJson);

    public async Task<FleetObservations> ReadFleetAsync(FleetLookup lookup, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        HostRuntime[] statuses = await db.AgentStatuses.AsNoTracking()
            .Where(x => lookup.Agents.Contains(x.Id))
            .Select(x => new HostRuntime(x.Id, x.RuntimeVersion, x.RuntimeIdentifier, x.LastHeartbeatAt,
                x.HeartbeatSafetyIntervalSeconds, x.RuntimeModuleFailuresJson)).ToArrayAsync(token);
        FleetRuntime[] runtimes = statuses.Select(x =>
        {
            AgentStatus.ModuleStatus? modules = AgentStatus.ReadModules(x.RuntimeModuleFailuresJson);
            return new FleetRuntime(x.Id, x.RuntimeVersion, x.RuntimeIdentifier, modules?.CpuFeatures,
                x.LastHeartbeatAt, x.HeartbeatSafetyIntervalSeconds, modules?.Failures?.Count);
        }).ToArray();
        AgentUpdateReceiptView[] receipts = lookup.Updates.Length == 0 ? [] : await db.UpdateReceipts.AsNoTracking()
            .Where(x => lookup.Agents.Contains(x.AgentId) && lookup.Updates.Contains(x.UpdateId) &&
                !db.UpdateReceipts.Any(other => other.UpdateId == x.UpdateId && other.Sequence > x.Sequence))
            .Select(x => new AgentUpdateReceiptView(x.UpdateId, x.Result, x.OccurredAt, x.ReceivedAt, x.RetryAllowed, x.Failure))
            .ToArrayAsync(token);
        return new(runtimes, receipts);
    }

    private sealed record RuntimeSnapshot(string? Version, string? Platform, DateTimeOffset? ReportedAt, string? Modules);

    public async Task<AgentVersionObservation?> GetAsync(Guid agentId, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        RuntimeSnapshot? agent = await db.AgentStatuses.AsNoTracking().Where(x => x.Id == agentId)
            .Select(x => new RuntimeSnapshot(x.RuntimeVersion, x.RuntimeIdentifier, x.RuntimeReportedAt, x.RuntimeModuleFailuresJson)).SingleOrDefaultAsync(token);
        AgentUpdateReceiptView[] receipts = await db.UpdateReceipts.AsNoTracking()
            .Where(x => x.AgentId == agentId && !db.UpdateReceipts.Any(other => other.UpdateId == x.UpdateId && other.Sequence > x.Sequence))
            .OrderByDescending(x => x.ReceivedAt).ThenByDescending(x => x.RowId).Take(10)
            .Select(x => new AgentUpdateReceiptView(x.UpdateId, x.Result, x.OccurredAt, x.ReceivedAt, x.RetryAllowed, x.Failure))
            .ToArrayAsync(token);
        AgentUpdateReceiptView? receipt = receipts.FirstOrDefault();
        AgentUpdateResultView? latest = null;
        if (receipt is not null && await targets.GetAsync(agentId, receipt.UpdateId, token) is { } target)
            latest = new(receipt.UpdateId, target.PackageVersion, receipt.Result, receipt.OccurredAt, receipt.ReceivedAt, receipt.RetryAllowed, receipt.Failure)
                { RuntimeIdentifier = target.RuntimeIdentifier };
        return agent is null && receipt is null ? null
            : new(agent?.Version, agent?.Platform, agent?.ReportedAt, latest)
                { RecentReceipts = receipts, CpuFeatures = AgentStatus.ReadModules(agent?.Modules)?.CpuFeatures };
    }
}
