using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

/// <summary>Reads host-owned Agent observations for a current Resources registration.</summary>
public sealed class HostAgentMonitoring(IDbContextFactory<HostMonitoringDbContext> contexts, TimeProvider clock)
{
    public async Task<SecurityObservation> GetSecurityObservationAsync(DeviceAgentState device, AgentRegistrationSummary? registration, CancellationToken token)
    {
        if (!device.Eligible || registration is null || registration.RevokedAt is not null || registration.DeviceGeneration != device.Generation)
            return new(device, null);
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        HostAgentStatus? status = await db.AgentStatuses.AsNoTracking().SingleOrDefaultAsync(x => x.Id == registration.Id, token);
        if (status is not null && (status.DeviceId != device.DeviceId || status.DeviceGeneration != device.Generation))
            throw new InvalidOperationException("Host status does not match the current Agent registration.");
        SecurityAgentObservation observation = new(registration.Id, registration.CreatedAt, status?.LastHeartbeatAt,
            status?.HeartbeatSafetyIntervalSeconds ?? 30, status?.QueueReportEpoch, status?.QueueReportSequence,
            status?.InventoryConfigurationEpoch, status?.InventoryConfigurationSequence, status?.InventoryConfigurationReportedAt, status?.InventoryConfigurationJson,
            status?.IntegrityConfigurationEpoch, status?.IntegrityConfigurationSequence, status?.IntegrityConfigurationReportedAt, status?.IntegrityConfigurationJson,
            status?.BaselineConfigurationReportedAt, status?.BaselineConfigurationJson);
        return new(device, observation);
    }

    public async Task<HostLogStatusView?> GetLogStatusAsync(DeviceAgentState device, AgentRegistrationSummary? registration, CancellationToken token)
    {
        if (!device.Eligible || registration is null || registration.RevokedAt is not null || registration.DeviceGeneration != device.Generation) return null;
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        HostAgentStatus? status = await db.AgentStatuses.AsNoTracking().SingleOrDefaultAsync(x => x.Id == registration.Id, token);
        if (status is null || status.DeviceId != device.DeviceId || status.DeviceGeneration != device.Generation ||
            status.LogStatusReportEpoch is null || status.LogStatusReportEpoch != status.QueueReportEpoch ||
            status.LogStatusReportSequence != status.QueueReportSequence || status.LogStatusReportedAt is not { } received ||
            status.LogStatusJson is not { Length: > 0 } json) return null;
        try
        {
            AgentLogStatusReport? report = JsonSerializer.Deserialize<AgentLogStatusReport>(json);
            return report?.IsValid() == true ? new(received, Math.Max(AgentMonitoring.OfflineAfterSeconds, status.HeartbeatSafetyIntervalSeconds * 3), report) : null;
        }
        catch (JsonException) { return null; }
    }

    public async Task<AgentQueueCapacityStatus> GetQueueCapacityStatusAsync(DeviceAgentState device, AgentRegistrationSummary? registration, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        List<AgentQueueCapacitySetting> rows = await db.Set<AgentQueueCapacitySetting>().FromSql($"SELECT * FROM [agent].[QueueCapacitySettings] WITH (HOLDLOCK) WHERE [DeviceId] IS NULL OR [DeviceId] = {device.DeviceId}")
            .AsNoTracking().ToListAsync(token);
        AgentQueueCapacitySnapshot desired = AgentQueueCapacityConfiguration.ToView(device.DeviceId, rows).Effective;
        QueueCapacityObservation? agent = null;
        if (device.Eligible && registration is not null && registration.RevokedAt is null && registration.DeviceGeneration == device.Generation)
        {
            HostAgentStatus? status = await db.AgentStatuses.AsNoTracking().SingleOrDefaultAsync(x => x.Id == registration.Id, token);
            if (status is not null && (status.DeviceId != device.DeviceId || status.DeviceGeneration != device.Generation))
                throw new InvalidOperationException("Host status does not match the current Agent registration.");
            agent = new QueueCapacityObservation(registration.CreatedAt, status?.LastHeartbeatAt, status?.HeartbeatSafetyIntervalSeconds ?? 30,
                status?.QueueReportEpoch, status?.QueueReportSequence, status?.QueueCapacityReportEpoch, status?.QueueCapacityReportSequence,
                status?.QueueCapacityReportedAt, status?.QueueCapacityAppliedRevision, status?.QueueCapacityAppliedBytes,
                status?.QueueCapacityAppliedBatches, status?.QueueCapacityAppliedAt, status?.QueueCapacityFailure);
        }
        AgentQueueCapacityStatus result = QueueCapacityStatusFormatter.Create(device, desired, agent, clock.GetUtcNow());
        await transaction.CommitAsync(token);
        return result;
    }

    public async Task<AgentSettingsStatus> GetSettingsStatusAsync(DeviceAgentState device, AgentRegistrationSummary? registration, CancellationToken token)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        List<AgentSetting> rows = await db.Set<AgentSetting>().FromSql($"SELECT * FROM [agent].[Settings] WITH (HOLDLOCK) WHERE [DeviceId] IS NULL OR [DeviceId] = {device.DeviceId}")
            .AsNoTracking().ToListAsync(token);
        AgentSettingsSnapshot desired = AgentConfiguration.ToView(device.DeviceId, rows).Effective;
        AgentSettingsObservation? agent = null;
        if (device.Eligible && registration is not null && registration.RevokedAt is null && registration.DeviceGeneration == device.Generation)
        {
            HostAgentStatus? status = await db.AgentStatuses.AsNoTracking().SingleOrDefaultAsync(x => x.Id == registration.Id, token);
            if (status is not null && (status.DeviceId != device.DeviceId || status.DeviceGeneration != device.Generation))
                throw new InvalidOperationException("Host status does not match the current Agent registration.");
            agent = new AgentSettingsObservation(registration.CreatedAt, status?.LastHeartbeatAt, status?.HeartbeatSafetyIntervalSeconds ?? 30,
                status?.ConfigurationReportedAt, status?.AppliedConfigurationRevision, status?.AppliedHeartbeatSeconds,
                status?.AppliedSettingsPollSeconds, status?.AppliedBatchIntervalSeconds, status?.ConfigurationAppliedAt, status?.ConfigurationFailure, status?.AppliedFeatures);
        }
        AgentSettingsStatus result = AgentSettingsStatusFormatter.Create(device, desired, agent, clock.GetUtcNow());
        await transaction.CommitAsync(token);
        return result;
    }

    private sealed record Heartbeat(long RowId, Guid Id, Guid DeviceId, long DeviceGeneration, DateTimeOffset? LastHeartbeatAt,
        int HeartbeatSafetyIntervalSeconds, string? RuntimeVersion, string? Modules);

    public async Task<IReadOnlyList<AgentConnectionStatus>> GetRecentAsync(
        Func<Guid[], Task<DeviceAgentOverview[]>> bindings, CancellationToken token)
    {
        const int limit = 10;
        const int batchSize = 32;
        List<AgentConnectionStatus> recent = new(limit);
        DateTimeOffset? before = null;
        long row = 0;
        while (recent.Count < limit)
        {
            Heartbeat[] batch;
            await using (HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token))
            {
                IQueryable<HostAgentStatus> query = db.AgentStatuses.AsNoTracking().Where(x => x.LastHeartbeatAt != null);
                if (before.HasValue)
                    query = query.Where(x => x.LastHeartbeatAt < before || x.LastHeartbeatAt == before && x.RowId < row);
                batch = await query.OrderByDescending(x => x.LastHeartbeatAt).ThenByDescending(x => x.RowId)
                    .Take(batchSize).Select(x => new Heartbeat(x.RowId, x.Id,
                        x.DeviceId, x.DeviceGeneration, x.LastHeartbeatAt, x.HeartbeatSafetyIntervalSeconds,
                        x.RuntimeVersion, x.RuntimeModuleFailuresJson)).ToArrayAsync(token);
            }
            if (batch.Length == 0) break;
            // A reinstalled Agent can leave older heartbeats. Only current, eligible bindings count.
            DeviceAgentOverview[] current = await bindings(batch.Select(x => x.DeviceId).Distinct().ToArray());
            Dictionary<Guid, DeviceAgentOverview> byDevice = current.ToDictionary(x => x.Device.DeviceId);
            DateTimeOffset now = clock.GetUtcNow();
            foreach (Heartbeat status in batch)
            {
                if (!byDevice.TryGetValue(status.DeviceId, out DeviceAgentOverview? device) ||
                    !device.Device.Eligible || device.Registration is not { RevokedAt: null } registration ||
                    registration.Id != status.Id || device.Device.Generation != status.DeviceGeneration ||
                    registration.DeviceGeneration != status.DeviceGeneration) continue;
                recent.Add(Connection(status.DeviceId, registration, status, now));
                if (recent.Count == limit) break;
            }
            if (batch.Length < batchSize) break;
            before = batch[^1].LastHeartbeatAt;
            row = batch[^1].RowId;
        }
        return recent;
    }

    public async Task<IReadOnlyDictionary<Guid, AgentConnectionStatus>> GetConnectionsAsync(IReadOnlyList<DeviceAgentOverview> devices, CancellationToken token)
    {
        Guid[] ids = devices.Where(x => x.Device.Eligible && x.Registration is not null).Select(x => x.Registration!.Id).ToArray();
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        Dictionary<Guid, Heartbeat> statuses = await db.AgentStatuses.AsNoTracking().Where(x => ids.Contains(x.Id))
            .Select(x => new Heartbeat(x.RowId, x.Id, x.DeviceId, x.DeviceGeneration, x.LastHeartbeatAt,
                x.HeartbeatSafetyIntervalSeconds, x.RuntimeVersion, x.RuntimeModuleFailuresJson))
            .ToDictionaryAsync(x => x.Id, token);
        DateTimeOffset now = clock.GetUtcNow();
        return devices.ToDictionary(x => x.Device.DeviceId, item =>
        {
            DeviceAgentState? device = item.Device;
            AgentRegistrationSummary? registration = item.Registration;
            if (!device.Eligible) return new AgentConnectionStatus(device.DeviceId, AgentConnectionState.Disabled, null, AgentMonitoring.OfflineAfterSeconds);
            if (registration is null || registration.RevokedAt is not null || registration.DeviceGeneration != device.Generation)
                return new AgentConnectionStatus(device.DeviceId, AgentConnectionState.NotRegistered, null, AgentMonitoring.OfflineAfterSeconds);
            statuses.TryGetValue(registration.Id, out Heartbeat? status);
            if (status is not null && (status.DeviceId != device.DeviceId || status.DeviceGeneration != device.Generation))
                throw new InvalidOperationException("Host status does not match the current Agent registration.");
            return Connection(device.DeviceId, registration, status, now);
        });
    }

    private static AgentConnectionStatus Connection(Guid deviceId, AgentRegistrationSummary registration, Heartbeat? status, DateTimeOffset now)
    {
        int timeout = Math.Max(AgentMonitoring.OfflineAfterSeconds, (status?.HeartbeatSafetyIntervalSeconds ?? 30) * 3);
        DateTimeOffset? last = status?.LastHeartbeatAt;
        DateTimeOffset basis = last ?? registration.CreatedAt;
        AgentConnectionState state = basis > now ? AgentConnectionState.ClockUncertain
            : now - basis >= TimeSpan.FromSeconds(timeout) ? AgentConnectionState.Offline
            : last is null ? AgentConnectionState.AwaitingFirstHeartbeat : AgentConnectionState.Online;
        return new AgentConnectionStatus(deviceId, state, last, timeout)
        {
            RuntimeVersion = status?.RuntimeVersion,
            FailedModuleCount = Domain.AgentStatus.ReadModules(status?.Modules)?.Failures?.Count
        };
    }

    public async Task<AgentConnectionStatus> GetAsync(DeviceAgentState device, AgentRegistrationSummary? registration, CancellationToken token)
    {
        if (!device.Eligible) return new(device.DeviceId, AgentConnectionState.Disabled, null, AgentMonitoring.OfflineAfterSeconds);
        if (registration is null || registration.RevokedAt is not null || registration.DeviceGeneration != device.Generation)
            return new(device.DeviceId, AgentConnectionState.NotRegistered, null, AgentMonitoring.OfflineAfterSeconds);

        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        HostAgentStatus agent = await db.AgentStatuses.AsNoTracking().SingleOrDefaultAsync(x => x.Id == registration.Id, token)
            ?? new HostAgentStatus(registration.Id, device.DeviceId, device.Generation, registration.CreatedAt);
        if (agent.DeviceId != device.DeviceId || agent.DeviceGeneration != device.Generation)
            throw new InvalidOperationException("Host status does not match the current Agent registration.");
        HostInboxState? inbox = await db.InboxStates.AsNoTracking().SingleOrDefaultAsync(x => x.Id == registration.Id, token);
        DateTimeOffset now = clock.GetUtcNow();
        int offlineAfter = Math.Max(AgentMonitoring.OfflineAfterSeconds, agent.HeartbeatSafetyIntervalSeconds * 3);
        DateTimeOffset basis = agent.LastHeartbeatAt ?? registration.CreatedAt;
        AgentConnectionState state = basis > now ? AgentConnectionState.ClockUncertain
            : now - basis >= TimeSpan.FromSeconds(offlineAfter) ? AgentConnectionState.Offline
            : agent.LastHeartbeatAt is null ? AgentConnectionState.AwaitingFirstHeartbeat : AgentConnectionState.Online;

        AgentQueueSnapshot? snapshot = agent.QueueTotalBytes is { } bytes && agent.QueueTotalBatches is { } batches &&
            agent.QueueQuarantinedBatches is { } quarantined && agent.QueueCapacityBytes is { } capacityBytes &&
            agent.QueueCapacityBatches is { } capacityBatches ? new(bytes, batches, quarantined, capacityBytes, capacityBatches) : null;
        AgentQuarantineBreakdown? details = agent.QuarantineInvalidLocal is { } invalid && agent.QuarantineBadRequest is { } bad &&
            agent.QuarantineConflict is { } conflict && agent.QuarantineTooLarge is { } tooLarge && agent.QuarantineUnsupported is { } unsupported &&
            agent.QuarantineExpired is { } expired && agent.QuarantineOther is { } other ? new(invalid, bad, conflict, tooLarge, unsupported, expired, other) : null;
        if (snapshot is null || agent.QueueReportEpoch is null || agent.QueueReportSequence is null ||
            agent.QuarantineReportEpoch != agent.QueueReportEpoch || agent.QuarantineReportSequence != agent.QueueReportSequence ||
            details?.IsValid(snapshot.QuarantinedBatches) != true) details = null;
        AgentQueueMonitoring? queue = agent.QueueReportedAt is { } reportedAt ? new(reportedAt, snapshot, details) : null;

        AgentMetricLossMonitoring? metricLoss = null;
        if (agent.MetricLossReportEpoch == agent.QueueReportEpoch && agent.MetricLossReportEpoch is not null &&
            agent.MetricLossReportSequence == agent.QueueReportSequence && agent.MetricLossReportedAt is { } lossReportedAt &&
            agent.MetricLossLedgerId is { } ledgerId && agent.MetricLossStartedAt is { } lossStartedAt &&
            agent.MetricLossBatches is { } lossBatches && agent.MetricLossRecords is { } lossRecords &&
            agent.MetricLossCompletenessUnknown is { } completenessUnknown)
        {
            AgentMetricLossReport loss = new(ledgerId, lossStartedAt, lossBatches, lossRecords, completenessUnknown);
            if (loss.IsValid()) metricLoss = new(lossReportedAt, loss);
        }

        var receipt = await db.ReceivedBatches.AsNoTracking().Where(x => x.AgentId == registration.Id && !EF.Property<bool>(x, "PendingDelivery"))
            .OrderByDescending(x => x.ReceivedAt).ThenByDescending(x => x.RowId)
            .Select(x => new { x.EnqueuedAt, x.ReceivedAt, x.RowId }).FirstOrDefaultAsync(token);
        DateTimeOffset? enqueuedAt = inbox?.LastBatchEnqueuedAt;
        DateTimeOffset? receivedAt = inbox?.LastBatchReceivedAt;
        if (receipt is not null && (receivedAt is null || receipt.ReceivedAt > receivedAt ||
            receipt.ReceivedAt == receivedAt && receipt.RowId > (inbox?.LastBatchReceiptRowId ?? 0)))
            (enqueuedAt, receivedAt) = (receipt.EnqueuedAt, receipt.ReceivedAt);
        AgentBatchTimeObservation? batchTime = enqueuedAt is { } enqueued && receivedAt is { } received
            ? new AgentBatchTimeObservation(enqueued, received, enqueued - received > TimeSpan.FromMinutes(5)) : null;
        (long Count, long Bytes) usage = inbox?.InboxReceiptCount is { } count && inbox.InboxReceiptPayloadBytes is { } size
            ? (Count: count, Bytes: size) : await AgentReceiptUsage.ReadAsync(db, registration.Id, token);
        AgentReceiptCapacity capacity = new(usage.Count, usage.Bytes, AgentBatchReceiver.MaximumRetainedBatchesPerAgent,
            AgentBatchReceiver.MaximumRetainedBytesPerAgent);
        AgentReplayIssueObservation? issue = inbox?.LastReplayIssue is { } reason && Enum.IsDefined(reason) && inbox.LastReplayIssueAt is { } issueAt
            ? new AgentReplayIssueObservation(reason, issueAt) : null;
        Domain.AgentStatus.ModuleStatus? modules = agent.ReadModules();
        AgentProcessMetrics? process = agent.RuntimeReportedAt is { } runtimeAt && (agent.RuntimeCpuPercent is not null || agent.RuntimeWorkingSetBytes is not null || modules is not null || agent.RuntimeIdentifier is not null)
            ? new AgentProcessMetrics(agent.RuntimeCpuPercent, agent.RuntimeWorkingSetBytes, runtimeAt, modules?.Failures, modules?.Capabilities, agent.RuntimeIdentifier) : null;
        return new(device.DeviceId, state, agent.LastHeartbeatAt, offlineAfter, queue, batchTime?.ReceivedAt, batchTime, capacity, issue, metricLoss, process)
        {
            RuntimeVersion = agent.RuntimeVersion,
            FailedModuleCount = modules?.Failures?.Count
        };
    }
}
