using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

public static class HostDeviceDeletion
{
    // Called inside the write transaction so a previously authenticated request cannot recreate deleted data.
    internal static Task<bool> IsDeletedAsync(DbContext db, Guid deviceId, CancellationToken token) =>
        db.Database.SqlQuery<Guid>($"SELECT DeviceId AS [Value] FROM agent.DeletedHostDevices WITH (HOLDLOCK) WHERE DeviceId = {deviceId}")
            .AnyAsync(token);

    public static async Task ExecuteAsync(HostMonitoringDbContext db, DeviceDeleted change, CancellationToken token)
    {
        if (change.DeviceId == Guid.Empty || change.AgentIds is null || change.AgentIds.Contains(Guid.Empty))
            throw new ArgumentException("Invalid device deletion.");

        Guid device = change.DeviceId;
        string agentIds = JsonSerializer.Serialize(change.AgentIds);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlAsync($"""
            IF NOT EXISTS (SELECT 1 FROM agent.DeletedHostDevices WITH (UPDLOCK,HOLDLOCK) WHERE DeviceId = {device})
                INSERT INTO agent.DeletedHostDevices(DeviceId) VALUES ({device});

            DECLARE @agents TABLE (Id uniqueidentifier PRIMARY KEY);
            INSERT INTO @agents
                SELECT Id FROM OPENJSON({agentIds}) WITH (Id uniqueidentifier '$')
                UNION SELECT Id FROM agent.HostInboxStates WHERE DeviceId = {device}
                UNION SELECT Id FROM agent.HostAgentStatuses WHERE DeviceId = {device};

            UPDATE audit SET AgentId = policy.AgentId, Kind = policy.Kind, Source = policy.Source, Dimension = policy.Dimension
            FROM agent.HostMetricThresholdAudits AS audit
            JOIN agent.HostMetricThresholds AS policy ON policy.Id = audit.ThresholdId
            WHERE policy.DeviceId = {device} AND audit.AgentId IS NULL;

            DELETE FROM agent.EsxiStates WHERE DeviceId = {device};
            DELETE FROM agent.DiagnosticIncidents WHERE DeviceId = {device};
            DELETE FROM agent.Watchdogs WHERE DeviceId = {device};
            DELETE FROM agent.VmInventories WHERE AgentId IN (SELECT Id FROM @agents);
            DELETE FROM agent.HostMetrics WHERE AgentId IN (SELECT Id FROM @agents);
            DELETE FROM agent.HostMetricRollups WHERE AgentId IN (SELECT Id FROM @agents);
            DELETE FROM agent.RuntimeObservations WHERE AgentId IN (SELECT Id FROM @agents);
            DELETE FROM agent.ReceivedBatches WHERE AgentId IN (SELECT Id FROM @agents);
            DELETE FROM agent.UpdateReceipts WHERE AgentId IN (SELECT Id FROM @agents);
            DELETE FROM agent.HostLogMessageIds WHERE AgentId IN (SELECT Id FROM @agents);
            DELETE FROM agent.HostSecurityBatches WHERE DeviceId = {device};
            DELETE FROM agent.HostMetricThresholds WHERE DeviceId = {device};
            DELETE FROM agent.HostLogSources WHERE DeviceId = {device};
            DELETE FROM agent.Settings WHERE DeviceId = {device};
            DELETE FROM agent.QueueCapacitySettings WHERE DeviceId = {device};
            DELETE FROM agent.MetricSettings WHERE DeviceId = {device};
            DELETE FROM agent.HostInboxStates WHERE DeviceId = {device};
            DELETE FROM agent.HostAgentStatuses WHERE DeviceId = {device};
            """, token);
        await transaction.CommitAsync(token);
    }
}
