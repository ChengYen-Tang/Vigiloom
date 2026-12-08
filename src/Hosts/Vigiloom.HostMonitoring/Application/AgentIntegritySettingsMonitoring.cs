using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal static class AgentIntegritySettingsMonitoring
{
    public static IntegritySettingsStatus Evaluate(Guid deviceId, DeviceAgentState device, SecurityAgentObservation? agent,
        IntegritySettingsSnapshot desired, DateTimeOffset now)
    {
        if (!device.Eligible) return Empty(AgentSettingsApplyState.Disabled);
        if (agent is null) return Empty(AgentSettingsApplyState.NotRegistered);
        bool matching = agent.QueueReportEpoch is not null && agent.QueueReportSequence is not null &&
            agent.IntegrityConfigurationEpoch == agent.QueueReportEpoch && agent.IntegrityConfigurationSequence == agent.QueueReportSequence;
        IntegritySettingsReport? report = null;
        if (matching && agent.IntegrityConfigurationJson is { } json)
        {
            try { report = JsonSerializer.Deserialize<IntegritySettingsReport>(json); }
            catch (JsonException) { }
            if (report is not null && !report.IsValid()) report = null;
        }
        DateTimeOffset? reportedAt = report is null ? null : agent.IntegrityConfigurationReportedAt;
        DateTimeOffset basis = agent.LastHeartbeatAt ?? agent.CreatedAt;
        int offlineAfter = Math.Max(AgentMonitoring.OfflineAfterSeconds, agent.HeartbeatSafetyIntervalSeconds * 3);
        AgentSettingsApplyState state = basis > now ? AgentSettingsApplyState.ClockUncertain
            : now - basis >= TimeSpan.FromSeconds(offlineAfter) ? AgentSettingsApplyState.Offline
            : agent.LastHeartbeatAt is null ? AgentSettingsApplyState.WaitingForHeartbeat
            : reportedAt is null ? AgentSettingsApplyState.WaitingForReport
            : reportedAt > now ? AgentSettingsApplyState.ClockUncertain
            : now - reportedAt >= TimeSpan.FromSeconds(offlineAfter) ? AgentSettingsApplyState.ReportStale
            : report!.Failure is not null ? AgentSettingsApplyState.Failed
            : report.AppliedRevision is null ? AgentSettingsApplyState.WaitingForReport
            : report.AppliedRevision == desired.Revision && report.AppliedGeneration == desired.Generation ? AgentSettingsApplyState.Applied : AgentSettingsApplyState.Pending;
        return new(deviceId, state, desired.Revision, desired.Generation, report?.AppliedRevision, report?.AppliedGeneration,
            report?.AppliedAt, reportedAt, report?.Failure);

        IntegritySettingsStatus Empty(AgentSettingsApplyState state) => new(deviceId, state, desired.Revision, desired.Generation, null, null, null, null, null);
    }
}
