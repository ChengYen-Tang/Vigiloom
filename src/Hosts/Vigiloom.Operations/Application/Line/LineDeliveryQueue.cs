using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application.Line;

/// <summary>Schedules new logical notifications through the shared transactional outbox.</summary>
public sealed class LineDeliveryQueue(IDbContextFactory<OperationsDbContext> contexts, OutboxWriter outbox, TimeProvider clock)
{
    public async Task<Guid?> EnqueueTestAsync(Guid groupId, CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        LineGroup? group = await db.LineGroups.AsNoTracking().SingleOrDefaultAsync(x => x.Id == groupId && x.Approved, token);
        bool configured = await db.LineSettings.AsNoTracking().AnyAsync(x => x.ProtectedAccessToken != null, token);
        if (group is null || !configured) return null;
        LineDelivery delivery = new()
        { GroupId = group.Id, Recipient = group.ExternalId,
            Text = "Vigiloom test notification: LINE notifications are connected.", CreatedAt = clock.GetUtcNow() };
        db.LineDeliveries.Add(delivery);
        await db.SaveChangesAsync(token);
        await outbox.WriteAsync(new(delivery.Id, LineDeliveryHandler.Type, "{}"),
            (SqlConnection)db.Database.GetDbConnection(), (SqlTransaction)transaction.GetDbTransaction(), token);
        await transaction.CommitAsync(token);
        return delivery.Id;
    }

    public async Task EnqueueNewAsync(CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        LineSettings? settings = await db.LineSettings.FromSqlRaw("SELECT * FROM [operations].[LineSettings] WITH (UPDLOCK, HOLDLOCK) WHERE [Slot] = 1")
            .SingleOrDefaultAsync(token);
        if (settings is not { Enabled: true }) return;

        Notification[] notifications = await db.Notifications.AsNoTracking().Where(x => x.RowId > settings.LastNotificationRowId)
            .OrderBy(x => x.RowId).Take(101).ToArrayAsync(token);
        if (notifications.Length == 0) return;
        int count = Math.Min(notifications.Length, 100);
        DateTimeOffset now = clock.GetUtcNow();
        if (settings.AggregationStartedAt is null)
        {
            settings.AggregationStartedAt = now;
            if (settings.AggregationSeconds > 0)
            {
                await db.SaveChangesAsync(token);
                await transaction.CommitAsync(token);
                return;
            }
        }
        if (now < settings.AggregationStartedAt.Value.AddSeconds(settings.AggregationSeconds)) return;
        LineGroup[] groups = await db.LineGroups.AsNoTracking().Where(x => x.Approved).ToArrayAsync(token);
        List<LineDelivery> deliveries = new();
        System.Text.StringBuilder text = new();
        Guid firstId = default;
        void Flush()
        {
            if (text.Length == 0) return;
            string message = text.ToString();
            foreach (LineGroup? group in groups)
                deliveries.Add(new LineDelivery { NotificationId = firstId, GroupId = group.Id,
                    Recipient = group.ExternalId, Text = message, CreatedAt = now });
            text.Clear();
        }
        for (int i = 0; i < count; i++)
        {
            Notification notification = notifications[i];
            string? entry = $"{notification.Title}\n{notification.Detail}";
            if (entry.Length > 5000)
            {
                int length = char.IsHighSurrogate(entry[4999]) ? 4999 : 5000;
                entry = entry[..length];
            }
            if (text.Length > 0 && text.Length + 2 + entry.Length > 5000) Flush();
            if (text.Length == 0) firstId = notification.Id;
            else text.Append("\n\n");
            text.Append(entry);
        }
        Flush();
        db.LineDeliveries.AddRange(deliveries);
        settings.LastNotificationRowId = notifications[count - 1].RowId;
        // Continue an already elapsed window on the next poll when there is backlog.
        if (notifications.Length <= count) settings.AggregationStartedAt = null;
        await db.SaveChangesAsync(token);
        SqlConnection connection = (SqlConnection)db.Database.GetDbConnection();
        SqlTransaction sqlTransaction = (SqlTransaction)transaction.GetDbTransaction();
        foreach (LineDelivery? delivery in deliveries)
            await outbox.WriteAsync(new(delivery.Id, LineDeliveryHandler.Type, "{}"), connection, sqlTransaction, token);
        await transaction.CommitAsync(token);
    }
}
