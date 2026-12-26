using Vigiloom.Observability.Application.Health;

namespace Vigiloom.Observability;

internal sealed class HealthWorker(HealthRunner runner, ILogger<HealthWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        List<Task> running = new(HealthRunner.Concurrency);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    Exception? failure = null;
                    for (int i = running.Count - 1; i >= 0; i--)
                    {
                        Task probe = running[i];
                        if (!probe.IsCompleted) continue;
                        running.RemoveAt(i);
                        if (probe.Exception is { } error) failure ??= error.GetBaseException();
                    }

                    if (failure is not null)
                        logger.LogWarning("Health probe failed: {ExceptionType}", failure.GetType().Name);
                    else if (running.Count < HealthRunner.Concurrency)
                        await runner.FillAsync(running, stoppingToken);

                    // A full claim can leave more due checks. Refill as slots open, even with a slow peer.
                    if (running.Count == HealthRunner.Concurrency)
                    {
                        await Task.WhenAny(running);
                        continue;
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception exception) { logger.LogWarning("Health scan failed: {ExceptionType}", exception.GetType().Name); }

                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            }
        }
        finally
        {
            await Task.WhenAll(running);
        }
    }
}

/// <summary>Refreshes network policy even while a scan is waiting on remote endpoints.</summary>
internal sealed class HealthPolicyWorker(HealthRunner runner, ILogger<HealthPolicyWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(1));
        do
        {
            try { await runner.RefreshNetworkPolicyAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogWarning("Health network policy refresh failed: {ExceptionType}", exception.GetType().Name); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

internal sealed class HealthExpiryWorker(HealthRunner runner, ILogger<HealthExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(5));
        do
        {
            try { await runner.ExpireStaleAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception) { logger.LogWarning("Health expiry scan failed: {ExceptionType}", exception.GetType().Name); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
