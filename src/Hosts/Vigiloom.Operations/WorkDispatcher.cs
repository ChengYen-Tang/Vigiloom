using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;

namespace Vigiloom.Operations;

internal sealed class WorkDispatcher(IServiceScopeFactory scopes, ILogger<WorkDispatcher> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(RunAsync(eventOnly: false, stoppingToken), RunAsync(eventOnly: true, stoppingToken));

    private async Task RunAsync(bool eventOnly, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using AsyncServiceScope scope = scopes.CreateAsyncScope();
                OutboxDispatcher dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
                if (eventOnly) await dispatcher.DispatchMessageTypeAsync(EventOutboxHandler.Type, stoppingToken);
                else await dispatcher.DispatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error) { logger.LogWarning(error, "Operations work dispatch failed; retrying."); }
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
