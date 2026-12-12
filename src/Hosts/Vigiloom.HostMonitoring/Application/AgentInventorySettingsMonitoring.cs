using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal static class AgentInventorySettingsMonitoring
{
    public static InventorySettingsStatus Evaluate(Guid deviceId, DeviceAgentState device, SecurityAgentObservation? agent,
        InventorySettingsSnapshot desired, DateTimeOffset now)
    {
        if (!device.Eligible) return new(deviceId, AgentSettingsApplyState.Disabled, desired, null, null, null, null);
        if (agent is null) return new(deviceId, AgentSettingsApplyState.NotRegistered, desired, null, null, null, null);
        bool matching = agent.QueueReportEpoch is not null && agent.QueueReportSequence is not null &&
            agent.InventoryConfigurationEpoch == agent.QueueReportEpoch && agent.InventoryConfigurationSequence == agent.QueueReportSequence;
        InventorySettingsReport? report = null;
        if (matching && agent.InventoryConfigurationJson is { } json)
        {
            try { report = JsonSerializer.Deserialize<InventorySettingsReport>(json); }
            catch (JsonException) { }
            if (report is not null && !report.IsValid()) report = null;
        }
        DateTimeOffset? reportedAt = report is null ? null : agent.InventoryConfigurationReportedAt;
        DateTimeOffset basis = agent.LastHeartbeatAt ?? agent.CreatedAt;
        int offlineAfter = Math.Max(AgentMonitoring.OfflineAfterSeconds, agent.HeartbeatSafetyIntervalSeconds * 3);
        AgentSettingsApplyState state = basis > now ? AgentSettingsApplyState.ClockUncertain
            : now - basis >= TimeSpan.FromSeconds(offlineAfter) ? AgentSettingsApplyState.Offline
            : agent.LastHeartbeatAt is null ? AgentSettingsApplyState.WaitingForHeartbeat
            : reportedAt is null ? AgentSettingsApplyState.WaitingForReport
            : reportedAt > now ? AgentSettingsApplyState.ClockUncertain
            : now - reportedAt >= TimeSpan.FromSeconds(offlineAfter) ? AgentSettingsApplyState.ReportStale
            : report!.Failure is not null ? AgentSettingsApplyState.Failed
            : report.Applied is null ? AgentSettingsApplyState.WaitingForReport
            : report.Applied.Revision == desired.Revision ? AgentSettingsApplyState.Applied : AgentSettingsApplyState.Pending;
        return new(deviceId, state, desired, report?.Applied, report?.AppliedAt, reportedAt, report?.Failure);
    }
}
