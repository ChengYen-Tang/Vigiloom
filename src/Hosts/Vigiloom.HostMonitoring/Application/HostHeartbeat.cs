using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

/// <summary>Stores Agent heartbeat and queue-session state in the host database.</summary>
public sealed class HostHeartbeat(IDbContextFactory<HostMonitoringDbContext> contexts, TimeProvider clock, ChangeSignals? changes = null)
{
    public async Task<AgentIdentityStatus> RecordAsync(RegisteredAgentIdentity identity, AgentHeartbeatReport? report, CancellationToken token)
    {
        if (report is not null && !report.IsValid()) throw new ArgumentException("Invalid Agent heartbeat report.", nameof(report));
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        HostAgentStatus? agent = await LockAndGetOrCreateAsync(db, identity, token);
        if (agent is null) return AgentIdentityStatus.Invalid;
        DateTimeOffset now = clock.GetUtcNow();
        agent.RecordHeartbeat(now);
        bool staleSession = report is not null && agent.QueueReportEpoch != report.Epoch;
        if (report is not null && !staleSession && agent.RecordQueueStatus(report.Sequence, report.Queue, report.Quarantine, now))
        {
            agent.RecordMetricLossStatus(report.MetricLoss, report.Sequence, now);
            agent.RecordLogStatus(report.LogStatus, report.Sequence, now);
            agent.RecordInventoryConfiguration(report.InventoryConfiguration, report.Sequence, now);
            agent.RecordIntegrityConfiguration(report.IntegrityConfiguration, report.Sequence, now);
            agent.RecordBaselineConfiguration(report.BaselineConfiguration, now);
            // Older Agents read native logs from the beginning. Only provision for
            // Agents reporting module capabilities and supporting an initial bookmark.
            if (report.Runtime is { Capabilities: not null } runtime &&
                (agent.RuntimeIdentifier != runtime.RuntimeIdentifier || agent.RuntimeVersion != runtime.Version))
                await HostLogDefaults.EnsureAsync(db, identity, runtime.RuntimeIdentifier, now, token);
            agent.RecordRuntime(report.Runtime, now);
            if (report.Configuration is { } settings) agent.RecordConfigurationStatus(settings, now);
            if (report.CapacityConfiguration is { } capacity) agent.RecordQueueCapacityStatus(capacity, report.Sequence, now);
        }
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        changes?.Mark(ChangeArea.Host);
        return staleSession ? AgentIdentityStatus.Conflict : AgentIdentityStatus.Success;
    }

    public async Task<AgentQueueSession?> GetSessionAsync(RegisteredAgentIdentity identity, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        SessionState? agent = await db.AgentStatuses.Where(x => x.Id == identity.AgentId)
            .Select(x => new SessionState(x.DeviceId, x.DeviceGeneration, x.QueueReportEpoch)).SingleOrDefaultAsync(token);
        return agent is not null && (agent.DeviceId != identity.DeviceId || agent.Generation != identity.DeviceGeneration)
            ? null : new AgentQueueSession(agent?.Epoch);
    }

    private sealed record SessionState(Guid DeviceId, long Generation, Guid? Epoch);

    public async Task<AgentIdentityStatus> BeginSessionAsync(RegisteredAgentIdentity identity, AgentQueueSessionRequest request, CancellationToken token)
    {
        if (request.Epoch.Version != 7 || request.ExpectedEpoch == request.Epoch) return AgentIdentityStatus.Invalid;
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        HostAgentStatus? agent = await LockAndGetOrCreateAsync(db, identity, token);
        if (agent is null) return AgentIdentityStatus.Invalid;
        if (agent.QueueReportEpoch == request.Epoch) return AgentIdentityStatus.Success;
        if (agent.QueueReportEpoch != request.ExpectedEpoch) return AgentIdentityStatus.Conflict;
        agent.BeginQueueSession(request.Epoch);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return AgentIdentityStatus.Success;
    }

    internal async Task<HostAgentStatus?> LockAndGetOrCreateAsync(HostMonitoringDbContext db, RegisteredAgentIdentity identity, CancellationToken token)
    {
        if (!await AgentDeviceLock.AcquireReceiptForDeviceAsync(db, identity.AgentId, identity.DeviceId, token)) return null;
        HostAgentStatus? agent = await db.AgentStatuses.SingleOrDefaultAsync(x => x.Id == identity.AgentId, token);
        if (agent is not null) return agent.DeviceId == identity.DeviceId && agent.DeviceGeneration == identity.DeviceGeneration ? agent : null;
        return db.AgentStatuses.Add(new HostAgentStatus(identity.AgentId, identity.DeviceId, identity.DeviceGeneration, clock.GetUtcNow())).Entity;
    }
}
