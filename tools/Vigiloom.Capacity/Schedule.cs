using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Vigiloom.Capacity;

// All three inputs share one clock. A slow round cannot shift subsequent arrival deadlines.
internal sealed class Schedule
{
    public const int Seconds = 30;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private long metricBytes;
    private int batches;
    private int lateFeedRounds;
    public void RecordLateRound() => Interlocked.Increment(ref lateFeedRounds);
    public DateTimeOffset Start { get; } = DateTimeOffset.UtcNow.AddSeconds(4);
    public double ElapsedMs => clock.Elapsed.TotalMilliseconds - 4000;

    public static int Due(int round, int index, int count) => round * Seconds * 1000 + index * (Seconds * 10) / count * 100;

    public void RecordMetricBatch(int bytes)
    {
        Interlocked.Add(ref metricBytes, bytes);
        Interlocked.Increment(ref batches);
    }

    public async ValueTask WaitUntilAsync(double due, CancellationToken token)
    {
        double wait = due - ElapsedMs;
        if (wait > 0) await Task.Delay((int)Math.Ceiling(wait), token);
    }

    public static async Task MeasureAsync(string connection, Hosts hosts, Applications apps, Probes probes, int[] workers, CancellationToken token)
    {
        using SocketCounters sockets = new();
        Schedule schedule = new();
        await probes.SpreadAsync(schedule.Start, token);
        Storage initial = await Storage.ReadAsync(connection, token);
        if (schedule.ElapsedMs > 0) throw new InvalidOperationException("Setup missed the scheduled start. Discard this run.");
        await schedule.WaitUntilAsync(0, token);
        (long sentStart, long receivedStart) = sockets.Read();
        using Process process = Process.GetCurrentProcess();
        TimeSpan initialCpu = process.TotalProcessorTime;
        long allocation = GC.GetTotalAllocatedBytes();
        int[] collections = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
        int plannedMs = workers.Length * Seconds * 1000;
        Task<int> probesRun = probes.PollAsync(workers, schedule, token);
        await Task.WhenAll(probesRun, FeedAsync(hosts.RunAsync), FeedAsync(apps.RunAsync), ObserveAsync());
        double elapsedMs = schedule.ElapsedMs;
        process.Refresh();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            plannedMs, elapsedMs, inFlightOverrunMs = Math.Max(0, elapsedMs - plannedMs), schedule.lateFeedRounds,
            cpuMs = (process.TotalProcessorTime - initialCpu).TotalMilliseconds,
            allocatedBytes = GC.GetTotalAllocatedBytes() - allocation, process.PeakWorkingSet64,
            schedule.batches, schedule.metricBytes, averageBatchBytes = (double)schedule.metricBytes / schedule.batches,
            collections = collections.Select((before, generation) => GC.CollectionCount(generation) - before),
            storage = (await Storage.ReadAsync(connection, token)).Since(initial)
        }));
        await probes.VerifyPacedAsync(schedule.Start, workers.Length, await probesRun, token);
        await hosts.VerifyAsync(workers.Length - 1, token);
        await apps.VerifyAsync(workers.Length - 1, token);

        async Task FeedAsync(Func<int, CancellationToken, Schedule?, Task> send)
        {
            for (int round = 0; round < workers.Length; ++round)
            {
                await schedule.WaitUntilAsync(round * Seconds * 1000, token);
                await send(round, token, schedule);
            }
        }

        async Task ObserveAsync()
        {
            await using SqlConnection monitor = new(connection);
            await monitor.OpenAsync(token);
            await using SqlCommand command = monitor.CreateCommand();
            command.CommandText = """
                SELECT COUNT(*), COALESCE(MAX(DATEDIFF(millisecond, DueAt, SYSDATETIMEOFFSET())), 0)
                FROM network.PingTargets WHERE Enabled = 1 AND DueAt <= SYSDATETIMEOFFSET();
                SELECT COUNT(*), COUNT(r.request_id), COUNT(CASE WHEN r.blocking_session_id > 0 THEN 1 END)
                FROM sys.dm_exec_sessions s LEFT JOIN sys.dm_exec_requests r ON r.session_id = s.session_id
                WHERE s.database_id = DB_ID() AND s.program_name LIKE 'Vigiloom.Capacity.%';
                SELECT total_log_size_in_bytes, used_log_space_in_bytes FROM sys.dm_db_log_space_usage;
                """;
            for (int due = 5000; due <= plannedMs; due += 5000)
            {
                await schedule.WaitUntilAsync(due, token);
                double atMs = schedule.ElapsedMs;
                await using SqlDataReader data = await command.ExecuteReaderAsync(token);
                await data.ReadAsync(token);
                int pending = data.GetInt32(0);
                int oldestMs = data.GetInt32(1);
                await data.NextResultAsync(token);
                await data.ReadAsync(token);
                int connections = data.GetInt32(0);
                int requests = data.GetInt32(1);
                int blocked = data.GetInt32(2);
                await data.NextResultAsync(token);
                await data.ReadAsync(token);
                (long sent, long received) = sockets.Read();
                process.Refresh();
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    atMs, samplerLagMs = atMs - due, pending, oldestMs, connections, requests, blocked,
                    logSizeBytes = data.GetInt64(0), logUsedBytes = data.GetInt64(1),
                    socketSentBytes = SocketCounters.Delta(sent, sentStart), socketReceivedBytes = SocketCounters.Delta(received, receivedStart),
                    process.WorkingSet64, ThreadPool.ThreadCount, ThreadPool.PendingWorkItemCount
                }));
            }
        }
    }
}
