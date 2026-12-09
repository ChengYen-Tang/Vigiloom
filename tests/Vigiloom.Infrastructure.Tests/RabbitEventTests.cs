using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.Infrastructure.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class RabbitEventTests(TestContext context)
{
    [TestMethod]
    public async Task PublisherResumesAfterUnroutableDeliveryAndConnectionClosure()
    {
        string? port = Environment.GetEnvironmentVariable("VIGILOOM_TEST_RABBITMQ_PORT");
        if (string.IsNullOrWhiteSpace(port)) Assert.Inconclusive("Set VIGILOOM_TEST_RABBITMQ_PORT to an isolated test broker.");
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["RabbitMQ:Port"] = port, ["RabbitMQ:HostName"] = "127.0.0.1" }).Build();
        string suffix = Guid.CreateVersion7().ToString("N");
        EventSubscription subscription = new("test.reconnect." + suffix, ["changed"]);
        EventTopology topology = new("test.reconnect.exchange." + suffix, [subscription]);
        CancellationToken token = context.CancellationToken;
        await using RabbitConnection connection = new(config);
        await using RabbitEventPublisher publisher = new(connection, topology);
        Guid[] ids = [Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7()];
        try
        {
            await publisher.PublishAsync(new(ids[0], "changed", "{}"), token);
            await Assert.ThrowsAsync<PublishException>(() => publisher.PublishAsync(new(Guid.CreateVersion7(), "unroutable", "{}"), token));
            await publisher.PublishAsync(new(ids[1], "changed", "{}"), token);

            IConnection originalBroker = await connection.GetAsync(token);
            await originalBroker.CloseAsync(token);
            await publisher.PublishAsync(new(ids[2], "changed", "{}"), token);

            IConnection broker = await connection.GetAsync(token);
            Assert.AreNotSame(originalBroker, broker);
            await using IChannel channel = await broker.CreateChannelAsync(cancellationToken: token);
            foreach (Guid id in ids)
            {
                BasicGetResult? received = await channel.BasicGetAsync(subscription.Queue, autoAck: true, token);
                Assert.IsNotNull(received);
                Assert.AreEqual(id.ToString("D"), received.BasicProperties.MessageId);
            }
            Assert.IsNull(await channel.BasicGetAsync(subscription.Queue, autoAck: true, token));
        }
        finally
        {
            IConnection broker = await connection.GetAsync(CancellationToken.None);
            await using IChannel channel = await broker.CreateChannelAsync(cancellationToken: CancellationToken.None);
            await channel.QueueDeleteAsync(subscription.Queue, ifUnused: false, ifEmpty: false, noWait: false, CancellationToken.None);
            await channel.ExchangeDeleteAsync(topology.Exchange, cancellationToken: CancellationToken.None);
        }
    }

    [TestMethod]
    public async Task FailedEventMovesBehindItsPredecessorWithoutChangingIdentity()
    {
        string? port = Environment.GetEnvironmentVariable("VIGILOOM_TEST_RABBITMQ_PORT");
        if (string.IsNullOrWhiteSpace(port)) Assert.Inconclusive("Set VIGILOOM_TEST_RABBITMQ_PORT to an isolated test broker.");
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["RabbitMQ:Port"] = port, ["RabbitMQ:HostName"] = "127.0.0.1" }).Build();
        string suffix = Guid.CreateVersion7().ToString("N");
        EventSubscription subscription = new("test.order." + suffix, ["changed"]);
        EventTopology topology = new("test.order.exchange." + suffix, [subscription]);
        await using RabbitConnection connection = new(config);
        OrderedCollector handler = new();
        using ServiceProvider services = new ServiceCollection().AddSingleton<IServiceEventHandler>(handler).BuildServiceProvider();
        using RabbitEventReceiver receiver = new(connection, topology, subscription, services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RabbitEventReceiver>.Instance);
        CancellationToken token = context.CancellationToken;
        try
        {
            await using RabbitEventPublisher publisher = new(connection, topology);
            Guid second = Guid.CreateVersion7();
            await publisher.PublishAsync(new(second, "changed", "second"), token);
            await publisher.PublishAsync(new(Guid.CreateVersion7(), "changed", "first"), token);
            await receiver.StartAsync(token);
            await handler.Completed.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
            Assert.AreEqual(second, handler.SecondId);
        }
        finally
        {
            await receiver.StopAsync(CancellationToken.None);
            RabbitMQ.Client.IConnection broker = await connection.GetAsync(CancellationToken.None);
            await using RabbitMQ.Client.IChannel channel = await broker.CreateChannelAsync(cancellationToken: CancellationToken.None);
            await channel.QueueDeleteAsync(subscription.Queue, ifUnused: false, ifEmpty: false, noWait: false, CancellationToken.None);
            await channel.ExchangeDeleteAsync(topology.Exchange, cancellationToken: CancellationToken.None);
        }
    }

    [TestMethod]
    public async Task PublishesToEachServiceAndSharesWorkBetweenInstances()
    {
        string? port = Environment.GetEnvironmentVariable("VIGILOOM_TEST_RABBITMQ_PORT");
        if (string.IsNullOrWhiteSpace(port)) Assert.Inconclusive("Set VIGILOOM_TEST_RABBITMQ_PORT to an isolated test broker.");
        IConfigurationRoot config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["RabbitMQ:Port"] = port, ["RabbitMQ:HostName"] = "127.0.0.1" }).Build();
        string suffix = Guid.CreateVersion7().ToString("N");
        EventSubscription first = new("test.first." + suffix, ["device.changed"]);
        EventSubscription second = new("test.second." + suffix, ["device.changed"]);
        EventTopology topology = new("test.exchange." + suffix, [first, second]);
        await using RabbitConnection connection = new(config);
        Collector receivedFirst = new(8);
        Collector receivedSecond = new(8);
        InstanceCollector firstWorker = new(receivedFirst);
        InstanceCollector secondWorker = new(receivedFirst);
        using ServiceProvider firstServices = new ServiceCollection().AddSingleton<IServiceEventHandler>(firstWorker).BuildServiceProvider();
        using ServiceProvider otherServices = new ServiceCollection().AddSingleton<IServiceEventHandler>(secondWorker).BuildServiceProvider();
        using ServiceProvider secondServices = new ServiceCollection().AddSingleton<IServiceEventHandler>(receivedSecond).BuildServiceProvider();
        using RabbitEventReceiver a = new(connection, topology, first, firstServices.GetRequiredService<IServiceScopeFactory>(), NullLogger<RabbitEventReceiver>.Instance);
        using RabbitEventReceiver b = new(connection, topology, first, otherServices.GetRequiredService<IServiceScopeFactory>(), NullLogger<RabbitEventReceiver>.Instance);
        using RabbitEventReceiver c = new(connection, topology, second, secondServices.GetRequiredService<IServiceScopeFactory>(), NullLogger<RabbitEventReceiver>.Instance);
        CancellationToken token = context.CancellationToken;
        try
        {
            await a.StartAsync(token); await b.StartAsync(token); await c.StartAsync(token);
            RabbitMQ.Client.IConnection broker = await connection.GetAsync(token);
            await using (RabbitMQ.Client.IChannel channel = await broker.CreateChannelAsync(cancellationToken: token))
            {
                await topology.DeclareAsync(channel, token);
                using CancellationTokenSource ready = CancellationTokenSource.CreateLinkedTokenSource(token);
                ready.CancelAfter(TimeSpan.FromSeconds(10));
                while ((await channel.QueueDeclarePassiveAsync(first.Queue, ready.Token)).ConsumerCount < 2 ||
                       (await channel.QueueDeclarePassiveAsync(second.Queue, ready.Token)).ConsumerCount < 1)
                    await Task.Delay(50, ready.Token);
            }
            await using RabbitEventPublisher publisher = new(connection, topology);
            Guid[] ids = Enumerable.Range(0, 8).Select(_ => Guid.CreateVersion7()).ToArray();
            await Task.WhenAll(ids.Select(id => publisher.PublishAsync(new(id, "device.changed", "{}"), token)));
            await Task.WhenAll(receivedFirst.Completed.Task, receivedSecond.Completed.Task).WaitAsync(TimeSpan.FromSeconds(20), token);
            Assert.AreSequenceEqual(ids, receivedFirst.Events.ToArray(), SequenceOrder.InAnyOrder);
            Assert.AreSequenceEqual(ids, receivedSecond.Events.ToArray(), SequenceOrder.InAnyOrder);
            Assert.IsGreaterThan(0, firstWorker.Count);
            Assert.IsGreaterThan(0, secondWorker.Count);
        }
        finally
        {
            await a.StopAsync(CancellationToken.None); await b.StopAsync(CancellationToken.None); await c.StopAsync(CancellationToken.None);
            RabbitMQ.Client.IConnection broker = await connection.GetAsync(CancellationToken.None);
            await using RabbitMQ.Client.IChannel channel = await broker.CreateChannelAsync(cancellationToken: CancellationToken.None);
            await channel.QueueDeleteAsync(first.Queue, ifUnused: false, ifEmpty: false, noWait: false, CancellationToken.None);
            await channel.QueueDeleteAsync(second.Queue, ifUnused: false, ifEmpty: false, noWait: false, CancellationToken.None);
            await channel.ExchangeDeleteAsync(topology.Exchange, cancellationToken: CancellationToken.None);
        }
    }

    private sealed class InstanceCollector(Collector collector) : IServiceEventHandler
    {
        private int count;
        public int Count => count;
        public async Task HandleAsync(ServiceEvent message, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref count);
            await Task.Delay(25, cancellationToken);
            await collector.HandleAsync(message, cancellationToken);
        }
    }

    private sealed class OrderedCollector : IServiceEventHandler
    {
        private bool firstReceived;
        public Guid SecondId { get; private set; }
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task HandleAsync(ServiceEvent message, CancellationToken cancellationToken)
        {
            if (message.Payload == "first") firstReceived = true;
            else if (!firstReceived) throw new InvalidOperationException("Waiting for predecessor.");
            else { SecondId = message.Id; Completed.TrySetResult(); }
            return Task.CompletedTask;
        }
    }

    private sealed class Collector(int count) : IServiceEventHandler
    {
        private readonly ConcurrentQueue<Guid> events = new();
        public IReadOnlyCollection<Guid> Events => events.ToArray();
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task HandleAsync(ServiceEvent message, CancellationToken cancellationToken)
        {
            events.Enqueue(message.Id);
            if (events.Count >= count) Completed.TrySetResult();
            return Task.CompletedTask;
        }
    }
}
