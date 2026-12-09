using System.Text.Json;
using RabbitMQ.Client;

namespace Vigiloom.Infrastructure.Messaging;

/// <summary>Publishes persistent events and waits for broker confirmation.</summary>
public sealed class RabbitEventPublisher(RabbitConnection connections, EventTopology topology) : IAsyncDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private IChannel? channel;
    private bool channelReady;

    public async Task PublishAsync(ServiceEvent message, CancellationToken token)
    {
        if (message.Id.Version != 7 || string.IsNullOrWhiteSpace(message.Kind)) throw new ArgumentException("A valid event is required.");
        await gate.WaitAsync(token);
        try
        {
            IChannel publisher = await GetChannelAsync(token);
            BasicProperties properties = new() { Persistent = true, MessageId = message.Id.ToString("D"), ContentType = "application/json" };
            await publisher.BasicPublishAsync(topology.Exchange, message.Kind, mandatory: true, properties,
                JsonSerializer.SerializeToUtf8Bytes(message), token);
        }
        catch
        {
            // Reopen and declare topology before the outbox retries an unconfirmed delivery.
            channelReady = false;
            throw;
        }
        finally { gate.Release(); }
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken token)
    {
        if (channelReady && channel is { IsOpen: true }) return channel;
        await DisposeChannelAsync();
        IConnection connection = await connections.GetAsync(token);
        channel = await connection.CreateChannelAsync(new CreateChannelOptions(
            publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), token);
        await topology.DeclareAsync(channel, token);
        channelReady = true;
        return channel;
    }

    private async ValueTask DisposeChannelAsync()
    {
        IChannel? previous = channel;
        channel = null;
        channelReady = false;
        if (previous is not null) await previous.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try { await DisposeChannelAsync(); }
        finally { gate.Release(); gate.Dispose(); }
    }
}
