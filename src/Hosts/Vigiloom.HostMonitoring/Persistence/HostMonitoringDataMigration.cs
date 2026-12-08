using Microsoft.EntityFrameworkCore;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.Infrastructure.Persistence;

namespace Vigiloom.HostMonitoring.Persistence;

public static class HostMonitoringDataMigration
{
    public static Task CopyAsync(string source, string target, CancellationToken token = default)
    {
        string[] tables = ["ReplayPolicies", "ReplayGenerations", "RuntimeObservations", "UpdateReceipts", "HostMetrics", "HostMetricRollups", "HostMetricRetentionSettings",
            "HostLogSources", "HostLogSourceAudits", "Settings", "SettingAudits", "QueueCapacitySettings", "QueueCapacityAudits",
            "HostMetricThresholds", "MetricSettings", "MetricSettingAudits"];
        List<SqlTableDataMigration.TableMapping> mappings = new()
        {
            new("agent", "Agents", "agent", "HostInboxStates"),
            new("agent", "Agents", "agent", "HostAgentStatuses"),
            new("agent", "ReceivedBatches", "agent", "ReceivedBatches", OptionalSourceColumns: ["PendingDelivery"]),
            new("agent", "HostLogs", "agent", "HostLogMessageIds")
        };
        mappings.AddRange(tables.Select(name => new SqlTableDataMigration.TableMapping("agent", name, "agent", name)));
        mappings.Add(new("agent", "HostMetricThresholdAudits", "agent", "HostMetricThresholdAudits",
            OptionalSourceColumns: ["AgentId", "Kind", "Source", "Dimension"]));
        return SqlTableDataMigration.CopyAsync(source, target, mappings, token);
    }

    public static async Task InitializeFreshAsync(IDbContextFactory<HostMonitoringDbContext> contexts, CancellationToken token = default)
    {
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        if (await db.ReplayPolicies.AnyAsync(token)) return;
        DateTimeOffset now = await db.Database.SqlQuery<DateTimeOffset>($"SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        AgentReplayPolicy policy = new();
        policy.InitializeFresh(now);
        policy.BeginCleanupCutover(now);
        db.ReplayPolicies.Add(policy);
        await db.SaveChangesAsync(token);
    }
}
