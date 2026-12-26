using Vigiloom.Contracts.Agent;

namespace Vigiloom.Agent.Hosting;

// Send immediately on startup. Advance only the first tick so a fleet restart
// does not synchronize every subsequent heartbeat or extend offline detection.
internal sealed class HeartbeatSchedule(TimeProvider clock, int advanceMs) : IDisposable
{
    private int seconds = AgentSettings.Default.HeartbeatSeconds;
    private readonly PeriodicTimer timer = new(TimeSpan.FromSeconds(AgentSettings.Default.HeartbeatSeconds) -
        TimeSpan.FromMilliseconds(advanceMs), clock);
    private bool firstTick = true;

    public void SetInterval(int intervalSeconds)
    {
        if (seconds == intervalSeconds) return;
        seconds = intervalSeconds;
        timer.Period = TimeSpan.FromSeconds(seconds) - (firstTick ? TimeSpan.FromMilliseconds(advanceMs) : TimeSpan.Zero);
    }

    public async ValueTask<bool> WaitForNextTickAsync(CancellationToken token)
    {
        if (!await timer.WaitForNextTickAsync(token)) return false;
        if (firstTick)
        {
            firstTick = false;
            timer.Period = TimeSpan.FromSeconds(seconds);
        }
        return true;
    }

    public void Dispose() => timer.Dispose();
}
