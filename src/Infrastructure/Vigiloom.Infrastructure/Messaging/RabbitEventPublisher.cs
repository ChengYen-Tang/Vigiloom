using System.Text.Json;
using RabbitMQ.Client;

namespace Vigiloom.Infrastructure.Messaging;

/// <summary>Publishes persistent events and waits for broker confirmation.</summary>
public sealed class RabbitEventPublisher(RabbitConnection connections, EventTopology topology)
{
    public async Task PublishAsync(ServiceEvent message, CancellationToken token)
    {
        if (message.Id.Version != 7 || string.IsNullOrWhiteSpace(message.Kind)) throw new ArgumentException("A valid event is required.");
        var connection = await connections.GetAsync(token);
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);
        await topology.DeclareAsync(channel, token);
        var properties = new BasicProperties { Persistent = true, MessageId = message.Id.ToString("D"), ContentType = "application/json" };
        await channel.BasicPublishAsync(topology.Exchange, message.Kind, mandatory: true, properties,
            JsonSerializer.SerializeToUtf8Bytes(message), token);
    }
}
