using Microsoft.Extensions.Configuration;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.Infrastructure.Tests;

[TestClass]
public sealed class EventOutboxTests
{
    [TestMethod]
    public async Task OnlyTransportLossPausesTheEventBacklog()
    {
        await using RabbitConnection broker = new(new ConfigurationBuilder().Build());
        await using RabbitEventPublisher publisher = new(broker, new EventTopology("test", []));
        EventOutboxHandler handler = new(publisher);
        Assert.IsTrue(handler.IsTransportUnavailable(new BrokerUnreachableException(new IOException())));
        Assert.IsTrue(handler.IsTransportUnavailable(Closed(ShutdownInitiator.Library, 0)));
        Assert.IsFalse(handler.IsTransportUnavailable(Closed(ShutdownInitiator.Peer, 406)));
        Assert.IsFalse(handler.IsTransportUnavailable(Closed(ShutdownInitiator.Library, 541)));
        Assert.IsFalse(handler.IsTransportUnavailable(Closed(ShutdownInitiator.Application, 0)));
        Assert.IsFalse(handler.IsTransportUnavailable(new InvalidOperationException()));

        static AlreadyClosedException Closed(ShutdownInitiator initiator, ushort code) =>
            new(new ShutdownEventArgs(initiator, code, "test"));
    }
}
