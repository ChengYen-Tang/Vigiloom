using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal sealed record AgentSettingsObservation(DateTimeOffset CreatedAt, DateTimeOffset? LastHeartbeatAt, int HeartbeatSafetyIntervalSeconds,
    DateTimeOffset? ConfigurationReportedAt, string? AppliedConfigurationRevision, int? AppliedHeartbeatSeconds,
    int? AppliedSettingsPollSeconds, int? AppliedBatchIntervalSeconds, DateTimeOffset? ConfigurationAppliedAt, AgentConfigurationFailure? ConfigurationFailure, AgentFeatures? AppliedFeatures = null);

internal static class AgentSettingsStatusFormatter
{
    internal static AgentSettingsStatus Create(DeviceAgentState device, AgentSettingsSnapshot desired, AgentSettingsObservation? agent, DateTimeOffset now)
    {
        Guid deviceId = device.DeviceId;
        if (!device.Eligible) return new(deviceId, AgentSettingsApplyState.Disabled, desired, null, null, null, null);
        if (agent is null) return new(deviceId, AgentSettingsApplyState.NotRegistered, desired, null, null, null, null);
        DateTimeOffset basis = agent.LastHeartbeatAt ?? agent.CreatedAt;
        int offlineAfter = Math.Max(AgentMonitoring.OfflineAfterSeconds, agent.HeartbeatSafetyIntervalSeconds * 3);
        AgentSettingsApplyState state = basis > now ? AgentSettingsApplyState.ClockUncertain
            : now - basis >= TimeSpan.FromSeconds(offlineAfter) ? AgentSettingsApplyState.Offline
            : agent.LastHeartbeatAt is null ? AgentSettingsApplyState.WaitingForHeartbeat
            : agent.ConfigurationReportedAt is null ? AgentSettingsApplyState.WaitingForReport
            : agent.ConfigurationReportedAt > now ? AgentSettingsApplyState.ClockUncertain
            : now - agent.ConfigurationReportedAt >= TimeSpan.FromSeconds(offlineAfter) ? AgentSettingsApplyState.ReportStale
            : agent.ConfigurationFailure is not null ? AgentSettingsApplyState.Failed
            : string.Equals(agent.AppliedConfigurationRevision, desired.Revision, StringComparison.Ordinal) &&
              (agent.AppliedFeatures ?? AgentFeatures.All) == (desired.Settings.Features ?? AgentFeatures.All) ? AgentSettingsApplyState.Applied
            : AgentSettingsApplyState.Pending;
        AgentSettingsSnapshot? applied = agent.AppliedConfigurationRevision is { } revision && agent.AppliedHeartbeatSeconds is { } heartbeat &&
            agent.AppliedSettingsPollSeconds is { } poll && agent.AppliedBatchIntervalSeconds is { } batch
            ? new AgentSettingsSnapshot(AgentSettingsSnapshot.CurrentSchema, revision, new AgentSettings(heartbeat, poll, batch) { Features = agent.AppliedFeatures }) : null;
        if (applied is not null && !applied.IsValid()) applied = null;
        if (state == AgentSettingsApplyState.Applied && applied is null) state = AgentSettingsApplyState.WaitingForReport;
        return new AgentSettingsStatus(deviceId, state, desired, applied, agent.ConfigurationAppliedAt, agent.ConfigurationReportedAt, agent.ConfigurationFailure);
    }
}
