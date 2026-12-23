using System.Text.Json;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Events;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Operations.Application;
using Vigiloom.Operations.Application.Timeline;

namespace Vigiloom.Operations.Work;

/// <summary>Persists Operations work and its delivery receipt in one transaction.</summary>
public sealed class OperationsWorkHandler(IConfiguration configuration, NotificationWriter notifications, OperationAuditWriter audits,
    TimelineWriter timeline, ChangeSignals? changes = null) : IServiceWorkHandler
{
    public async Task<string?> ExecuteAsync(ServiceWork work, CancellationToken cancellationToken)
    {
        string connection = configuration.GetConnectionString("Operations")
            ?? throw new InvalidOperationException("ConnectionStrings:Operations is required.");
        TransactionalWorkHandler handler = new(connection, async (item, db, transaction, token) =>
        {
            if (item.Kind == nameof(DeviceDeleted))
            {
                DeviceDeleted deleted = JsonSerializer.Deserialize<DeviceDeleted>(item.Payload)
                    ?? throw new InvalidOperationException("Missing device deletion.");
                await DeviceHistoryDeletion.ApplyAsync(deleted, db, transaction, token);
            }
            else if (item.Kind == nameof(ApplicationHistoryDeleted))
            {
                ApplicationHistoryDeleted deleted = JsonSerializer.Deserialize<ApplicationHistoryDeleted>(item.Payload)
                    ?? throw new InvalidOperationException("Missing application deletion.");
                await ApplicationHistoryDeletion.ApplyAsync(deleted, db, transaction, token);
            }
            else if (item.Kind == nameof(ServiceInstanceDeleted))
            {
                ServiceInstanceDeleted deleted = JsonSerializer.Deserialize<ServiceInstanceDeleted>(item.Payload)
                    ?? throw new InvalidOperationException("Missing instance deletion.");
                await InstanceHistoryDeletion.ApplyAsync(deleted, db, transaction, token);
            }
            else if (item.Kind == NotificationWork.Kind)
            {
                NotificationRequest request = JsonSerializer.Deserialize<NotificationRequest>(item.Payload)
                    ?? throw new InvalidOperationException("Notification work is empty.");
                await notifications.WriteAsync(request, db, transaction, token);
            }
            else if (item.Kind == OperationAuditWork.Kind)
            {
                OperationAudit audit = JsonSerializer.Deserialize<OperationAudit>(item.Payload)
                    ?? throw new InvalidOperationException("Audit work is empty.");
                await audits.AppendAsync(db, transaction, audit, token);
            }
            else if (item.Kind == EventTimelineWork.Kind)
            {
                EventTimelineDelivery delivery = JsonSerializer.Deserialize<EventTimelineDelivery>(item.Payload)
                    ?? throw new InvalidOperationException("Timeline work is empty.");
                await timeline.AppendAsync(delivery, db, transaction, token);
            }
            else if (item.Kind == EventTimelineWork.BatchKind)
            {
                EventTimelineBatch batch = JsonSerializer.Deserialize<EventTimelineBatch>(item.Payload)
                    ?? throw new InvalidOperationException("Timeline batch is empty.");
                await timeline.AppendBatchAsync(batch.Items, db, transaction, token);
            }
            else if (item.Kind == PingTransitionDelivery.Kind)
            {
                PingTransitionDelivery delivery = JsonSerializer.Deserialize<PingTransitionDelivery>(item.Payload)
                    ?? throw new InvalidOperationException("Ping transition is empty.");
                await new PingTransitionReceiver().ApplyAsync(delivery, db, transaction, token);
            }
            else if (item.Kind == HealthTransitionDelivery.Kind)
            {
                HealthTransitionDelivery delivery = JsonSerializer.Deserialize<HealthTransitionDelivery>(item.Payload)
                    ?? throw new InvalidOperationException("Health transition is empty.");
                await new HealthTransitionReceiver(timeline).ApplyAsync(delivery, Guid.Parse(item.DeliveryId!), db, transaction, token);
            }
            else await audits.AppendAsync(db, transaction, ResourceAudit.Convert(item), token);
            return null;
        });
        string? result = await handler.ExecuteAsync(work, cancellationToken);
        if (work.Kind is NotificationWork.Kind or EventTimelineWork.Kind or EventTimelineWork.BatchKind or
            PingTransitionDelivery.Kind or HealthTransitionDelivery.Kind)
            changes?.Mark(ChangeArea.Events);
        return result;
    }
}
