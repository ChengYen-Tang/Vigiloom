using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application;

/// <summary>Records target outages and recovery in the measurement transaction.</summary>
public sealed class PingAlertSink : IPingTransitionSink
{
    public async Task RecordAsync(PingTransition transition, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        if (transition.Current is not (Reachability.Unreachable or Reachability.Reachable)) return;
        DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>()
            .UseSqlServer(connection, sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)
                .MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
        await using OperationsDbContext db = new(options);
        await db.Database.UseTransactionAsync(transaction, token);
        if (await StageAsync(transition, db, token)) await db.SaveChangesAsync(token);
    }

    internal static async Task<bool> StageAsync(PingTransition transition, OperationsDbContext db, CancellationToken token)
    {
        if (transition.Current is not (Reachability.Unreachable or Reachability.Reachable)) return false;
        PingAlert? alert = await db.PingAlerts.SingleOrDefaultAsync(x => x.DeviceId == transition.DeviceId &&
            x.Target == transition.Target && x.RecoveredAt == null, token);
        if (transition.Current == Reachability.Unreachable)
        {
            if (alert is not null) return false;
            alert = new PingAlert { DeviceId = transition.DeviceId, Target = transition.Target, OpenedAt = transition.OccurredAt };
            db.PingAlerts.Add(alert);
        }
        else
        {
            if (alert is null) return false;
            alert.RecoveredAt = transition.OccurredAt;
        }
        PingAlertEvent alertEvent = new()
        { AlertId = alert.Id, Generation = transition.Generation,
            OccurredAt = transition.OccurredAt, IsRecovery = transition.Current == Reachability.Reachable,
            DeviceName = transition.Device.Name, GroupsJson = JsonSerializer.Serialize(transition.Device.Groups) };
        db.PingAlertEvents.Add(alertEvent);
        string groups = transition.Device.Groups.Count == 0 ? "None" : string.Join(", ", transition.Device.Groups.Select(x => x.Name));
        string title = transition.Current == Reachability.Reachable ? "Ping recovered" : "Ping unreachable";
        NotificationWriter.Add(db, new NotificationRequest(alertEvent.MessageId, "ping", transition.OccurredAt, title,
            $"Device: {transition.Device.Name}; Target: {transition.Target}; Groups: {groups}", ResourceId: transition.DeviceId));
        return true;
    }
}
