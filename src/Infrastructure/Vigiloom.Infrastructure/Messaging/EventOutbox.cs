using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Vigiloom.Infrastructure.Scheduling.Outbox;

namespace Vigiloom.Infrastructure.Messaging;

/// <summary>Writes an event in the business transaction, preserving its ID across retries.</summary>
public sealed class EventOutbox(OutboxWriter outbox)
{
    public static OutboxMessage Wrap(Guid id, string kind, string payload) =>
        new(id, EventOutboxHandler.Type, JsonSerializer.Serialize(new ServiceEvent(id, kind, payload)));

    public Task WriteAsync(ServiceEvent message, DbContext db, CancellationToken token, int delaySeconds = 0) =>
        outbox.WriteAsync(Wrap(message.Id, message.Kind, message.Payload), db, token, delaySeconds);

    public Task WriteAsync(ServiceEvent message, SqlConnection connection, SqlTransaction transaction, CancellationToken token) =>
        outbox.WriteAsync(Wrap(message.Id, message.Kind, message.Payload), connection, transaction, token);
}

/// <summary>Only acknowledges an outbox event after the broker confirms publication.</summary>
public sealed class EventOutboxHandler(RabbitEventPublisher publisher) : IOutboxHandler
{
    public const string Type = "rabbitmq.service-event";
    public string MessageType => Type;
    public bool KeepRetrying => true;
    public bool ClearPayloadAfterCompletion => true;
    // An established socket can close before the publisher observes the channel shutdown.
    // Keep that delivery at the head of the backlog, just like a failed connection attempt.
    public bool IsTransportUnavailable(Exception error) => error is BrokerUnreachableException or
        AlreadyClosedException { ShutdownReason.Initiator: ShutdownInitiator.Library, ShutdownReason.ReplyCode: 0 };
    public Task HandleAsync(OutboxMessage message, SqlConnection connection, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        ServiceEvent item = JsonSerializer.Deserialize<ServiceEvent>(message.Payload) ?? throw new InvalidOperationException("Missing event.");
        if (item.Id != message.MessageId) throw new InvalidOperationException("Event ID does not match the outbox.");
        return publisher.PublishAsync(item, cancellationToken);
    }
}
