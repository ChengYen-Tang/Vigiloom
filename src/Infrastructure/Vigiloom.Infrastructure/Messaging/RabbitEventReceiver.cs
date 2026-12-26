using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Vigiloom.Infrastructure.Messaging;

/// <summary>Consumes one service queue, acknowledging only after the handler succeeds.</summary>
public sealed class RabbitEventReceiver(RabbitConnection connections, EventTopology topology, EventSubscription subscription,
    IServiceScopeFactory scopes, ILogger<RabbitEventReceiver> logger, int consumerCount = 1) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(consumerCount);
        return Task.WhenAll(Enumerable.Range(0, consumerCount).Select(_ => ConsumeAsync(stoppingToken)));
    }

    private async Task ConsumeAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                IConnection connection = await connections.GetAsync(stoppingToken);
                await using IChannel channel = await connection.CreateChannelAsync(new CreateChannelOptions(
                    publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), stoppingToken);
                await topology.DeclareAsync(channel, stoppingToken);
                await channel.BasicQosAsync(0, 1, false, stoppingToken);
                AsyncEventingBasicConsumer? consumer = new(channel);
                TaskCompletionSource? unregistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                consumer.UnregisteredAsync += (_, _) => { unregistered.TrySetResult(); return Task.CompletedTask; };
                consumer.ReceivedAsync += async (_, delivery) =>
                {
                    try
                    {
                        ServiceEvent message = JsonSerializer.Deserialize<ServiceEvent>(delivery.Body.Span)
                            ?? throw new InvalidOperationException("The event is empty.");
                        if (message.Id.Version != 7 || message.Id.ToString("D") != delivery.BasicProperties.MessageId ||
                            (message.Kind != delivery.RoutingKey && delivery.RoutingKey != subscription.Queue)) throw new InvalidOperationException("Invalid event identity.");
                        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                        await scope.ServiceProvider.GetRequiredService<IServiceEventHandler>().HandleAsync(message, stoppingToken);
                        await channel.BasicAckAsync(delivery.DeliveryTag, false, stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
                    catch (Exception ex)
                    {
                        logger.LogWarning("Event processing or acknowledgment failed: {ExceptionType}", ex.GetType().Name);
                        // The broker requeues unacknowledged messages on disconnect. Waiting here
                        // delays channel shutdown and a closed connection cannot republish them.
                        if (!connection.IsOpen || !channel.IsOpen) return;
                        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                        // Republish to the back of this queue so a missing predecessor can be handled.
                        // Ack only after the broker confirms the replacement; retries preserve MessageId.
                        try
                        {
                            BasicProperties properties = new() { Persistent = true, MessageId = delivery.BasicProperties.MessageId, ContentType = "application/json" };
                            await channel.BasicPublishAsync("", subscription.Queue, mandatory: true, properties, delivery.Body, stoppingToken);
                            await channel.BasicAckAsync(delivery.DeliveryTag, false, stoppingToken);
                        }
                        catch
                        {
                            await channel.BasicNackAsync(delivery.DeliveryTag, false, true, stoppingToken);
                        }
                    }
                };
                await channel.BasicConsumeAsync(subscription.Queue, autoAck: false, consumer, stoppingToken);
                while (channel.IsOpen && !unregistered.Task.IsCompleted && !stoppingToken.IsCancellationRequested)
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning("Event receiver unavailable: {ExceptionType}", ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }
}
