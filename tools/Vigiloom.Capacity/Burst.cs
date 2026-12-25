using System.Diagnostics;
using System.Text.Json;

namespace Vigiloom.Capacity;

internal static class Burst
{
    public static async Task RunAsync(string name, int count, int concurrency, Func<int, CancellationToken, Task> execute, CancellationToken token)
    {
        double[] processing = new double[count];
        double[] endToEnd = new double[count];
        Stopwatch clock = Stopwatch.StartNew();
        await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = token },
            async (index, ct) =>
            {
                long start = Stopwatch.GetTimestamp();
                await execute(index, ct);
                processing[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                endToEnd[index] = clock.Elapsed.TotalMilliseconds;
            });
        clock.Stop();
        Array.Sort(processing);
        Array.Sort(endToEnd);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            name, count, concurrency, perSecond = count / clock.Elapsed.TotalSeconds,
            p50 = processing[count / 2], p95 = processing[count * 95 / 100], p99 = processing[count * 99 / 100],
            completionP95 = endToEnd[count * 95 / 100], drainMs = clock.Elapsed.TotalMilliseconds
        }));
    }
}
