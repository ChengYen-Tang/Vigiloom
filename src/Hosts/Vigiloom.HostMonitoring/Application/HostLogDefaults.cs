using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

internal static class HostLogDefaults
{
    private static readonly string[] WindowsChannels = ["System", "Application", "Microsoft-Windows-Sysmon/Operational"];

    // Called while the heartbeat holds the device lock and transaction.
    internal static async Task EnsureAsync(HostMonitoringDbContext db, RegisteredAgentIdentity identity,
        string runtime, DateTimeOffset now, CancellationToken token)
    {
        bool linux = runtime == "linux-x64";
        AgentLogSourceKind kind = linux ? AgentLogSourceKind.Journal : AgentLogSourceKind.WindowsEvent;
        string[] targets = linux ? ["local"] : WindowsChannels;
        Guid device = identity.DeviceId;
        // Retired and disabled sources both represent explicit administrator choices.
        IQueryable<HostLogSource> sources = db.Set<HostLogSource>().FromSql(
            $"SELECT * FROM [agent].[HostLogSources] WITH (UPDLOCK, HOLDLOCK) WHERE [DeviceId] = {device}");
        List<string> existing = await sources.Where(x => x.Kind == kind && targets.Contains(x.Target))
            .Select(x => x.Target).Distinct().ToListAsync(token);
        if (targets.All(target => existing.Contains(target, StringComparer.OrdinalIgnoreCase))) return;
        int available = AgentLogSettingsSnapshot.MaximumSources - await sources.CountAsync(x => x.RetiredAt == null, token);
        List<HostLogSource> created = [];
        foreach (string target in targets.Except(existing, StringComparer.OrdinalIgnoreCase).Take(available))
        {
            string name = linux ? "systemd journal" : target;
            created.Add(new(device, kind, name, target, true, null, identity.AgentId, now));
        }
        if (created.Count == 0) return;
        db.AddRange(created);
        await db.SaveChangesAsync(token);
        // Source rowversions are assigned by SQL Server. The caller commits both writes.
        foreach (HostLogSource source in created)
            db.Add(new HostLogSourceAudit(source, HostLogSourceAction.Created));
    }
}
