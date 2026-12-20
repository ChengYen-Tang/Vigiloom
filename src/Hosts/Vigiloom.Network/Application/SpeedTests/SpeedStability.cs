namespace Vigiloom.Network.Application.SpeedTests;

internal readonly record struct SpeedPhaseResult(long Bytes, long Milliseconds, int Failures, bool TimedOut, bool Stable = false, string? FirstFailure = null)
{
    internal bool HasEnoughData(int targetMilliseconds) => Stable || Milliseconds >= targetMilliseconds;
}

// Only decides when to stop. The displayed rate still uses the original trimmed samples.
internal sealed class SpeedStability
{
    internal const int IntervalMilliseconds = 1000;
    private const int MinimumMilliseconds = 5000;
    private readonly double[] rates = new double[4];
    private int count;
    private long lastTime, lastBytes;

    internal bool Record(long elapsed, long bytes)
    {
        long duration = elapsed - lastTime;
        if (duration < IntervalMilliseconds) return false;
        double rate = (bytes - lastBytes) / (double)duration;
        lastTime = elapsed;
        lastBytes = bytes;

        // A stall or delayed timer must not look like several steady intervals.
        if (rate <= 0 || duration >= 2 * IntervalMilliseconds)
        {
            count = 0;
            return false;
        }

        rates[count++ % rates.Length] = rate;
        if (elapsed < MinimumMilliseconds || count < rates.Length) return false;
        Span<double> sorted = stackalloc double[rates.Length];
        rates.CopyTo(sorted);
        sorted.Sort();
        double median = (sorted[1] + sorted[2]) / 2;
        return sorted[0] >= median * 0.90 && sorted[^1] <= median * 1.10;
    }
}
