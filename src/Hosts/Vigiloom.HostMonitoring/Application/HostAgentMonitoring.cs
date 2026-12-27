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
    public async Task<VmOverview?> ReadMachinesAsync(DeviceAgentState device, AgentRegistrationSummary? registration,
        Guid? vmId, int hours, CancellationToken token)
    {
        if (!device.Eligible || registration is not { RevokedAt: null } || registration.DeviceGeneration != device.Generation ||
            hours is not (1 or 6 or 12 or 24)) return null;
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        byte[]? payload = await (from inventory in db.VmInventories
            join state in db.InboxStates on inventory.AgentId equals state.Id
            where inventory.AgentId == registration.Id && state.DeviceId == device.DeviceId && state.DeviceGeneration == device.Generation
            select inventory.Snapshot).SingleOrDefaultAsync(token);
        if (payload is null || !VmBatch.TryRead(payload, out VmBatch? batch)) return null;
        DateTimeOffset now = clock.GetUtcNow();
        List<VmPerformance> history = [];
        if (vmId is Guid id && batch.Items.Any(vm => vm.Id == id))
        {
            DateTimeOffset start = now.AddHours(-hours);
            history = await db.VmSamples.Where(s => s.AgentId == registration.Id && s.VmId == id && s.At >= start && s.At <= batch.EnqueuedAt)
                .OrderBy(s => s.At).Select(s => new VmPerformance(s.At, s.CpuPercent, s.MemoryBytes, s.ReceiveBytesPerSecond,
                    s.SendBytesPerSecond)).ToListAsync(token);
        }
        return new(batch, now - batch.EnqueuedAt > TimeSpan.FromSeconds(3 * VmBatch.IntervalSeconds), history);
    }

    private sealed record Bound<T>(Guid DeviceId, long Generation, T Value)
    {
        public T For(DeviceAgentState device) => DeviceId == device.DeviceId && Generation == device.Generation
            ? Value : throw new InvalidOperationException("Host status does not match the current Agent registration.");
    }

    public async Task<SecurityObservation> GetSecurityObservationAsync(DeviceAgentState device, AgentRegistrationSummary? registration, CancellationToken token)
    {
        if (!device.Eligible || registration is null || registration.RevokedAt is not null || registration.DeviceGeneration != device.Generation)
            return new(device, null);
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        Bound<SecurityAgentObservation>? status = await db.AgentStatuses.Where(x => x.Id == registration.Id)
            .Select(x => new Bound<SecurityAgentObservation>(x.DeviceId, x.DeviceGeneration,
                new SecurityAgentObservation(x.Id, registration.CreatedAt, x.LastHeartbeatAt, x.HeartbeatSafetyIntervalSeconds,
                    x.QueueReportEpoch, x.QueueReportSequence, x.InventoryConfigurationEpoch, x.InventoryConfigurationSequence,
                    x.InventoryConfigurationReportedAt, x.InventoryConfigurationJson, x.IntegrityConfigurationEpoch,
                    x.IntegrityConfigurationSequence, x.IntegrityConfigurationReportedAt, x.IntegrityConfigurationJson,
                    x.BaselineConfigurationReportedAt, x.BaselineConfigurationJson))).SingleOrDefaultAsync(token);
        return new(device, status?.For(device) ?? new(registration.Id, registration.CreatedAt, null, 30, null, null,
            null, null, null, null, null, null, null, null, null, null));
    }

    public async Task<HostLogStatusView?> GetLogStatusAsync(DeviceAgentState device, AgentRegistrationSummary? registration, CancellationToken token)
    {
        if (!device.Eligible || registration is null || registration.RevokedAt is not null || registration.DeviceGeneration != device.Generation) return null;
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        LogReport? status = await db.AgentStatuses
            .Where(x => x.Id == registration.Id && x.DeviceId == device.DeviceId && x.DeviceGeneration == device.Generation &&
                x.LogStatusReportEpoch != null && x.LogStatusReportEpoch == x.QueueReportEpoch &&
                x.LogStatusReportSequence == x.QueueReportSequence)
            .Select(x => new LogReport(x.LogStatusReportedAt, x.HeartbeatSafetyIntervalSeconds, x.LogStatusJson))
            .SingleOrDefaultAsync(token);
        if (status?.ReceivedAt is not { } received || status.Json is not { Length: > 0 } json) return null;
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
            Bound<QueueCapacityObservation>? status = await db.AgentStatuses.Where(x => x.Id == registration.Id)
                .Select(x => new Bound<QueueCapacityObservation>(x.DeviceId, x.DeviceGeneration,
                    new QueueCapacityObservation(registration.CreatedAt, x.LastHeartbeatAt, x.HeartbeatSafetyIntervalSeconds,
                        x.QueueReportEpoch, x.QueueReportSequence, x.QueueCapacityReportEpoch, x.QueueCapacityReportSequence,
                        x.QueueCapacityReportedAt, x.QueueCapacityAppliedRevision, x.QueueCapacityAppliedBytes,
                        x.QueueCapacityAppliedBatches, x.QueueCapacityAppliedAt, x.QueueCapacityFailure))).SingleOrDefaultAsync(token);
            agent = status?.For(device) ?? new(registration.CreatedAt, null, 30, null, null, null, null, null, null, null, null, null, null);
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
            Bound<AgentSettingsObservation>? status = await db.AgentStatuses.Where(x => x.Id == registration.Id)
                .Select(x => new Bound<AgentSettingsObservation>(x.DeviceId, x.DeviceGeneration,
                    new AgentSettingsObservation(registration.CreatedAt, x.LastHeartbeatAt, x.HeartbeatSafetyIntervalSeconds,
                        x.ConfigurationReportedAt, x.AppliedConfigurationRevision, x.AppliedHeartbeatSeconds, x.AppliedSettingsPollSeconds,
                        x.AppliedBatchIntervalSeconds, x.ConfigurationAppliedAt, x.ConfigurationFailure, x.AppliedFeatures))).SingleOrDefaultAsync(token);
            agent = status?.For(device) ?? new(registration.CreatedAt, null, 30, null, null, null, null, null, null, null);
        }
        AgentSettingsStatus result = AgentSettingsStatusFormatter.Create(device, desired, agent, clock.GetUtcNow());
        await transaction.CommitAsync(token);
        return result;
    }

    private sealed record LogReport(DateTimeOffset? ReceivedAt, int HeartbeatSafetyIntervalSeconds, string? Json);
    private sealed record Receipt(DateTimeOffset EnqueuedAt, DateTimeOffset ReceivedAt, long RowId);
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
        AgentConnectionState state = AgentConnectionStatus.Evaluate(registration.CreatedAt, last, timeout, now);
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

        Receipt? receipt = await db.ReceivedBatches.AsNoTracking().Where(x => x.AgentId == registration.Id && !EF.Property<bool>(x, "PendingDelivery"))
            .OrderByDescending(x => x.ReceivedAt).ThenByDescending(x => x.RowId)
            .Select(x => new Receipt(x.EnqueuedAt, x.ReceivedAt, x.RowId)).FirstOrDefaultAsync(token);
        DateTimeOffset? enqueuedAt = inbox?.LastBatchEnqueuedAt;
        DateTimeOffset? receivedAt = inbox?.LastBatchReceivedAt;
        if (receipt is not null && (receivedAt is null || receipt.ReceivedAt > receivedAt ||
            receipt.ReceivedAt == receivedAt && receipt.RowId > (inbox?.LastBatchReceiptRowId ?? 0)))
            (enqueuedAt, receivedAt) = (receipt.EnqueuedAt, receipt.ReceivedAt);
        AgentBatchTimeObservation? batchTime = enqueuedAt is { } enqueued && receivedAt is { } received
            ? new AgentBatchTimeObservation(enqueued, received, enqueued - received > TimeSpan.FromMinutes(5)) : null;
        AgentReplayIssueObservation? issue = inbox?.LastReplayIssue is { } reason && Enum.IsDefined(reason) && inbox.LastReplayIssueAt is { } issueAt
            ? new AgentReplayIssueObservation(reason, issueAt) : null;
        Domain.AgentStatus.ModuleStatus? modules = agent.ReadModules();
        AgentProcessMetrics? process = agent.RuntimeReportedAt is { } runtimeAt && (agent.RuntimeCpuPercent is not null || agent.RuntimeWorkingSetBytes is not null || modules is not null || agent.RuntimeIdentifier is not null)
            ? new AgentProcessMetrics(agent.RuntimeCpuPercent, agent.RuntimeWorkingSetBytes, runtimeAt, modules?.Failures, modules?.Capabilities, agent.RuntimeIdentifier) : null;
        return new(device.DeviceId, state, agent.LastHeartbeatAt, offlineAfter, queue, batchTime?.ReceivedAt, batchTime, issue, metricLoss, process)
        {
            RuntimeVersion = agent.RuntimeVersion,
            HasVirtualization = await db.VmInventories.AnyAsync(x => x.AgentId == registration.Id && x.Snapshot != null, token),
            FailedModuleCount = modules?.Failures?.Count
        };
    }
}
