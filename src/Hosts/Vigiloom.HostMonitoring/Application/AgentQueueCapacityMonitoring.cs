using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal sealed record QueueCapacityObservation(DateTimeOffset CreatedAt, DateTimeOffset? LastHeartbeatAt, int HeartbeatSafetyIntervalSeconds,
    Guid? QueueReportEpoch, long? QueueReportSequence, Guid? QueueCapacityReportEpoch, long? QueueCapacityReportSequence,
    DateTimeOffset? QueueCapacityReportedAt, string? QueueCapacityAppliedRevision, long? QueueCapacityAppliedBytes,
    int? QueueCapacityAppliedBatches, DateTimeOffset? QueueCapacityAppliedAt, AgentConfigurationFailure? QueueCapacityFailure);

internal static class QueueCapacityStatusFormatter
{
    internal static AgentQueueCapacityStatus Create(DeviceAgentState device, AgentQueueCapacitySnapshot desired, QueueCapacityObservation? agent, DateTimeOffset now)
    {
        Guid deviceId = device.DeviceId;
        if (!device.Eligible) return new(deviceId, AgentSettingsApplyState.Disabled, desired, null, null, null, null);
        if (agent is null) return new(deviceId, AgentSettingsApplyState.NotRegistered, desired, null, null, null, null);
        bool matching = agent.QueueReportEpoch is not null && agent.QueueReportSequence is not null &&
            agent.QueueCapacityReportEpoch == agent.QueueReportEpoch && agent.QueueCapacityReportSequence == agent.QueueReportSequence;
        DateTimeOffset? reportedAt = matching ? agent.QueueCapacityReportedAt : null;
        AgentConfigurationFailure? failure = matching ? agent.QueueCapacityFailure : null;
        AgentQueueCapacitySnapshot? applied = matching && agent.QueueCapacityAppliedRevision is { } revision &&
            agent.QueueCapacityAppliedBytes is { } bytes && agent.QueueCapacityAppliedBatches is { } batches
                ? new(AgentQueueCapacitySnapshot.CurrentSchema, revision, new(bytes, batches)) : null;
        if (applied is not null && !applied.IsValid()) applied = null;
        DateTimeOffset basis = agent.LastHeartbeatAt ?? agent.CreatedAt;
        int offlineAfter = Math.Max(AgentMonitoring.OfflineAfterSeconds, agent.HeartbeatSafetyIntervalSeconds * 3);
        AgentSettingsApplyState state = basis > now ? AgentSettingsApplyState.ClockUncertain
            : now - basis >= TimeSpan.FromSeconds(offlineAfter) ? AgentSettingsApplyState.Offline
            : agent.LastHeartbeatAt is null ? AgentSettingsApplyState.WaitingForHeartbeat
            : reportedAt is null ? AgentSettingsApplyState.WaitingForReport
            : reportedAt > now ? AgentSettingsApplyState.ClockUncertain
            : now - reportedAt >= TimeSpan.FromSeconds(offlineAfter) ? AgentSettingsApplyState.ReportStale
            : failure is not null ? AgentSettingsApplyState.Failed
            : applied is null ? AgentSettingsApplyState.WaitingForReport
            : string.Equals(applied.Revision, desired.Revision, StringComparison.Ordinal) ? AgentSettingsApplyState.Applied
            : AgentSettingsApplyState.Pending;
        return new AgentQueueCapacityStatus(deviceId, state, desired, applied, matching ? agent.QueueCapacityAppliedAt : null, reportedAt, failure);
    }
}
