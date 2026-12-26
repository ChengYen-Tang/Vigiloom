using System.Diagnostics;
using System.Text.Json;

namespace Vigiloom.Capacity;

internal static class Burst
{
    public static async Task RunAsync(string name, int count, int concurrency, Func<int, CancellationToken, Task> execute, CancellationToken token,
        Schedule? schedule = null, int round = 0)
    {
        double[] processing = new double[count];
        double[] endToEnd = new double[count];
        double[]? waits = schedule is null ? null : new double[count];
        Stopwatch clock = Stopwatch.StartNew();
        await Parallel.ForAsync(0, count, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = token },
            async (index, ct) =>
            {
                double due = 0;
                if (schedule is not null)
                {
                    due = Schedule.Due(round, index, count);
                    await schedule.WaitUntilAsync(due, ct);
                    waits![index] = schedule.ElapsedMs - due;
                }
                long start = Stopwatch.GetTimestamp();
                await execute(index, ct);
                processing[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                endToEnd[index] = schedule is null ? clock.Elapsed.TotalMilliseconds : schedule.ElapsedMs - due;
            });
        clock.Stop();
        if (schedule is not null)
        {
            double deadlineOverrunMs = Math.Max(0, schedule.ElapsedMs - Schedule.Due(round + 1, 0, count));
            if (deadlineOverrunMs > 0) schedule.RecordLateRound();
            Array.Sort(waits!);
            Console.WriteLine(JsonSerializer.Serialize(new { name, round, queueP95 = waits![count * 95 / 100],
                queueMax = waits[^1], deadlineOverrunMs }));
        }
        Array.Sort(processing);
        Array.Sort(endToEnd);
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            name, count, concurrency, perSecond = count / clock.Elapsed.TotalSeconds,
            busyFraction = processing.Sum() / (concurrency * clock.Elapsed.TotalMilliseconds),
            p50 = processing[count / 2], p95 = processing[count * 95 / 100], p99 = processing[count * 99 / 100],
            completionP95 = endToEnd[count * 95 / 100], drainMs = clock.Elapsed.TotalMilliseconds
        }));
    }
}
