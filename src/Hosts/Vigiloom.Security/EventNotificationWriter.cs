using System.Data.Common;
using System.Text.Json;
using System.Text.Encodings.Web;
using Microsoft.Data.SqlClient;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.Security;

/// <summary>Records security notifications alongside the source transaction for Operations delivery.</summary>
internal sealed class EventNotificationWriter(OutboxWriter outbox) : INotificationWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public Task WriteAsync(NotificationRequest request, DbConnection connection, DbTransaction transaction, CancellationToken token) =>
        WriteBatchAsync([request], connection, transaction, token);

    public async Task WriteBatchAsync(IReadOnlyList<NotificationRequest> requests, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        if (requests.Count == 0) return;
        if (connection is not SqlConnection sql || transaction is not SqlTransaction sqlTransaction)
            throw new ArgumentException("An active SQL Server transaction is required.");
        Dictionary<Guid, NotificationRequest>? unique = new();
        foreach (NotificationRequest? request in requests)
        {
            if (request.MessageId.Version != 7) throw new ArgumentException("Notification message IDs must be UUID v7.", nameof(requests));
            if (unique.TryGetValue(request.MessageId, out NotificationRequest? previous) && previous != request)
                throw new InvalidOperationException("Different notifications use the same message ID.");
            unique[request.MessageId] = request;
        }
        foreach (NotificationRequest? request in unique.Values)
        {
            ServiceWork work = new(NotificationWork.Kind, JsonSerializer.Serialize(request, JsonOptions));
            await outbox.WriteAsync(EventOutbox.Wrap(Guid.CreateVersion7(), work.Kind, work.Payload), sql, sqlTransaction, token);
        }
    }
}
