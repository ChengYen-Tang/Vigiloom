using Microsoft.Extensions.Configuration;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.Operations.Tests.Fixtures;

internal sealed class TestBroker(string port, string prefix) : IAsyncDisposable
{
    internal Dictionary<string, string?> Settings { get; } = new()
    {
        ["RabbitMQ:HostName"] = "127.0.0.1",
        ["RabbitMQ:Port"] = port,
        ["RabbitMQ:Exchange"] = prefix + ".events",
        ["RabbitMQ:Queues:network"] = prefix + ".network",
        ["RabbitMQ:Queues:agent"] = prefix + ".agent",
        ["RabbitMQ:Queues:observability"] = prefix + ".observability",
        ["RabbitMQ:Queues:operations"] = prefix + ".operations",
        ["RabbitMQ:Queues:security"] = prefix + ".security",
        ["RabbitMQ:Queues:resources"] = prefix + ".resources"
    };

    public async ValueTask DisposeAsync()
    {
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(Settings).Build();
        EventTopology topology = VigiloomEventTopology.Create(configuration);
        await using RabbitConnection connection = new(configuration);
        RabbitMQ.Client.IConnection broker = await connection.GetAsync(CancellationToken.None);
        await using RabbitMQ.Client.IChannel channel = await broker.CreateChannelAsync(cancellationToken: CancellationToken.None);
        await topology.DeclareAsync(channel, CancellationToken.None);
        foreach (EventSubscription subscription in topology.Subscriptions)
            await channel.QueueDeleteAsync(subscription.Queue, ifUnused: false, ifEmpty: false, noWait: false, CancellationToken.None);
        await channel.ExchangeDeleteAsync(topology.Exchange, cancellationToken: CancellationToken.None);
    }
}
