using RabbitMQ.Client;

namespace Vigiloom.Infrastructure.Messaging;

/// <summary>Declares durable service queues before events are published.</summary>
public sealed class EventTopology(string exchange, IReadOnlyList<EventSubscription> subscriptions)
{
    public string Exchange { get; } = exchange;
    public IReadOnlyList<EventSubscription> Subscriptions { get; } = subscriptions;

    public async Task DeclareAsync(IChannel channel, CancellationToken token)
    {
        await channel.ExchangeDeclareAsync(Exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: token);
        foreach (EventSubscription? subscription in Subscriptions)
        {
            await channel.QueueDeclareAsync(subscription.Queue, durable: true, exclusive: false, autoDelete: false, cancellationToken: token);
            foreach (string? kind in subscription.Kinds)
                await channel.QueueBindAsync(subscription.Queue, Exchange, kind, cancellationToken: token);
        }
    }
}
