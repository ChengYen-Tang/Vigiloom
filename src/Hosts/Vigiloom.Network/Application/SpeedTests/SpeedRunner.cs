using Microsoft.Extensions.Logging;

namespace Vigiloom.Network.Application.SpeedTests;

public sealed class SpeedRunner(SpeedQueue queue, ISpeedProbe probe, ILogger<SpeedRunner> logger)
{
    public async Task RunOnceAsync(CancellationToken token)
    {
        SpeedLease? lease = await queue.ClaimAsync(token);
        if (lease is null) return;
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<SpeedMeasurement>? measurement = probe.MeasureAsync(lease, stop.Token);
        try
        {
            while (!measurement.IsCompleted)
            {
                await Task.WhenAny(measurement, Task.Delay(500, stop.Token));
                if (measurement.IsCompleted) break;
                if (stop.IsCancellationRequested || !await queue.MayContinueAsync(lease, token)) { await stop.CancelAsync(); break; }
            }
            SpeedMeasurement result = await measurement;
            using CancellationTokenSource finish = new(TimeSpan.FromSeconds(10));
            await queue.CompleteAsync(lease, result, finish.Token);
        }
        catch
        {
            await stop.CancelAsync();
            try { await measurement; } catch (Exception exception) { logger.LogWarning("Speed test stopped: {ExceptionType}", exception.GetType().Name); }
            throw;
        }
    }
}
