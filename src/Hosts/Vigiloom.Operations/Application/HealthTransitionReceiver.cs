using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;
using Vigiloom.Operations.Application.Timeline;

namespace Vigiloom.Operations.Application;

/// <summary>Applies service health transitions in source order.</summary>
public sealed class HealthTransitionReceiver(TimelineWriter timeline)
{
    public async Task ApplyAsync(HealthTransitionDelivery delivery, Guid deliveryId, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        HealthTransition? transition = delivery.Transition;
        if (transition is null || transition.TargetId.Version != 7 || transition.ServiceId.Version != 7 ||
            transition.InstanceId is { Version: not 7 } || (transition.InstanceRetired && transition.InstanceId is null) ||
            transition.Generation <= delivery.PreviousTransitionGeneration ||
            delivery.PreviousTransitionGeneration < 0 || transition.ObservedAt == default || !Enum.IsDefined(transition.State) ||
            string.IsNullOrWhiteSpace(transition.ServiceName) || transition.Environment is null || delivery.Groups is null)
            throw new ArgumentException("Invalid health transition.");
        DbContextOptions<OperationsDbContext> options = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(connection,
            sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel).MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
        await using OperationsDbContext db = new(options);
        await db.Database.UseTransactionAsync(transaction, token);
        if ((await ApplicationHistoryDeletion.FindDeletedAsync(db, [transition.ServiceId], token)).Length != 0) return;
        if (transition.InstanceId is Guid instanceId &&
            (await InstanceHistoryDeletion.FindDeletedAsync(db, [instanceId], token)).Length != 0) return;
        HealthTransitionCursor? cursor = await db.Set<HealthTransitionCursor>().FromSql($"SELECT * FROM operations.HealthTransitionCursors WITH (UPDLOCK, HOLDLOCK) WHERE TargetId = {transition.TargetId}")
            .SingleOrDefaultAsync(token);
        long current = cursor?.Generation ?? 0;
        if (current >= transition.Generation) return;
        if (current != delivery.PreviousTransitionGeneration)
            throw new InvalidOperationException("An earlier health transition has not yet been processed.");
        if (cursor is null) { cursor = new HealthTransitionCursor { TargetId = transition.TargetId }; db.Add(cursor); }
        cursor.Generation = transition.Generation;
        await db.SaveChangesAsync(token);
        await new ServiceHealthAlertSink().RecordAsync(transition, delivery.Groups, connection, transaction, token);
        if (current != 0 || transition.State != ServiceHealthState.Healthy)
        {
            string summary = transition.FromMetrics ? $"服務指標：{transition.State}" : $"服務健康檢查：{transition.State}";
            string link = transition.FromMetrics
                ? $"/services/{transition.ServiceId:D}/incident-evidence?fromUnix={transition.ObservedAt.AddMinutes(-30).ToUnixTimeSeconds()}&toUnix={transition.ObservedAt.AddMinutes(31).ToUnixTimeSeconds()}"
                : $"/services/{transition.ServiceId:D}";
            EventTimelineEntry entry = new("service-health", transition.ObservedAt, transition.ServiceId, "service",
                summary, $"檢查 {transition.TargetId:D}", link);
            await timeline.AppendAsync(new(deliveryId, entry), connection, transaction, token);
        }
    }

}
