using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Contracts.Devices;
using Vigiloom.HostMonitoring.Domain.Diagnostics;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application.Diagnostics;

internal sealed class DiagnosticStore(IDbContextFactory<HostMonitoringDbContext> contexts, TimeProvider clock,
    DiagnosticVolume volume)
{
    public async Task<WatchdogResponse?> ReceiveAsync(RegisteredAgentIdentity identity, WatchdogReport report,
        CancellationToken token)
    {
        DateTimeOffset now = clock.GetUtcNow();
        if (identity.DeviceId != report.DeviceId || !ReportValidation.Valid(report, now)) return null;
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        if (!await AgentDeviceLock.AcquireReceiptForDeviceAsync(db, identity.AgentId, identity.DeviceId, token)) return null;
        WatchdogState? state = await db.Watchdogs.FindAsync([identity.AgentId], token);
        if (state is null)
        {
            state = new() { AgentId = identity.AgentId, DeviceId = identity.DeviceId, Version = report.UpdaterVersion, SampleJson = "" };
            db.Watchdogs.Add(state);
        }
        if (state.DeviceId != identity.DeviceId) return null;
        bool unresponsive = false;
        if (state.ObservedAt < report.Sample.At || state.ReceivedAt < now.AddMinutes(-10))
        {
            state.ObservedAt = report.Sample.At;
            state.ReceivedAt = now;
            state.Version = report.UpdaterVersion;
            unresponsive = await MissingBothSignalsAsync(db, identity, report.Sample, now, token);
            state.SampleJson = JsonSerializer.Serialize(unresponsive
                ? report.Sample with { Condition = AgentCondition.Unresponsive } : report.Sample);
        }
        if (report.Result is { } result && state.CommandId == result.Id && state.Succeeded is null)
            state.Succeeded = result.Succeeded;

        List<Guid> acknowledged = [];
        Guid? upload = null;
        if (report.Incidents.Length > 0)
        {
            Guid[] ids = report.Incidents.Select(i => i.Incident.Id).ToArray();
            Dictionary<Guid, Incident> existing = await db.Incidents.Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, token);
            foreach (PendingIncident pending in report.Incidents)
            {
                DiagnosticIncident i = pending.Incident;
                if (i.FirstAt <= now.AddDays(-DiagnosticLimits.RetentionDays))
                {
                    acknowledged.Add(i.Id);
                    continue;
                }
                if (!existing.TryGetValue(i.Id, out Incident? row))
                {
                    if (i.Manual && (state.CommandId != i.Id || state.Restart))
                    {
                        // A newer command can supersede a collection while the Updater is offline.
                        // Discard its payload without granting storage or blocking unrelated reports.
                        if (state.CommandId is null || state.CommandId == i.Id) return null;
                        acknowledged.Add(i.Id);
                        continue;
                    }
                    row = new()
                    {
                        Id = i.Id, DeviceId = identity.DeviceId, AgentId = identity.AgentId, Manual = i.Manual,
                        FirstAt = i.FirstAt, Condition = i.Condition, Fingerprint = i.Fingerprint
                    };
                    db.Incidents.Add(row);
                }
                else if (row.AgentId != identity.AgentId || row.DeviceId != identity.DeviceId || row.Manual != i.Manual ||
                    row.FirstAt != i.FirstAt || row.Fingerprint != i.Fingerprint || row.Condition != i.Condition) return null;
                if (row.Occurrences < i.Occurrences)
                {
                    row.Occurrences = i.Occurrences;
                    row.LastAt = i.LastAt;
                }
                if (!i.Ready) continue;
                if (row.StoredAt is null && !row.SummaryOnly)
                {
                    if (pending.PackageBytes == 0 || !await volume.AllowsAsync(db, row, pending.PackageBytes, now, token))
                        row.SummaryOnly = true;
                    else
                    {
                        upload ??= row.Id;
                        continue;
                    }
                }
                acknowledged.Add(i.Id);
            }
        }
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        WatchdogCommand? command = state.CommandId is Guid id && state.Succeeded is null &&
            state.RequestedAt >= now.AddMinutes(-10) ? new(id, state.Restart) : null;
        return new([.. acknowledged], upload, command, unresponsive);
    }

    private static async Task<bool> MissingBothSignalsAsync(HostMonitoringDbContext db, RegisteredAgentIdentity identity,
        ServiceSample sample, DateTimeOffset now, CancellationToken token)
    {
        if (sample is not { Condition: AgentCondition.Unknown, ProcessId: > 0,
            Pulse: { Stopping: false, HeartbeatSeconds: >= 10 and <= 300, HeartbeatAccepted: { } accepted } pulse } ||
            pulse.ProcessId != sample.ProcessId || pulse.StartedAt > accepted || accepted > pulse.RecordedAt ||
            sample.At - pulse.RecordedAt < TimeSpan.FromSeconds(Math.Max(180, 3 * pulse.HeartbeatSeconds))) return false;

        // Use the server clock for receipt time. A stalled local writer alone is insufficient.
        Heartbeat? heartbeat = await db.AgentStatuses.AsNoTracking()
            .Where(s => s.Id == identity.AgentId && s.DeviceId == identity.DeviceId)
            .Select(s => new Heartbeat(s.LastHeartbeatAt, s.HeartbeatSafetyIntervalSeconds)).SingleOrDefaultAsync(token);
        return heartbeat?.At is { } last && now - last >= TimeSpan.FromSeconds(AgentConnectionStatus.TimeoutSeconds(heartbeat.Seconds));
    }

    private sealed record Heartbeat(DateTimeOffset? At, int Seconds);
}
