using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Capacity;

internal static class ChannelProbe
{
    public static async Task RunAsync(string database, int count, int lanes, int spreadMs, int replicas, CancellationToken token)
    {
        using WorkloadPool host = new(database, "channels");
        await using ResourceProbe resources = new(database);
        await using AgentTraffic traffic = new(host.ConnectionString, resources.Address, count, null, countChannels: true);
        for (int i = 1; i < replicas; ++i) traffic.AddReplica(database);
        await resources.SeedAsync(count, token, traffic);
        Hosts hosts = new(host.ConnectionString, count, traffic, lanes);
        await hosts.InitializeAsync(token);
        HubConnection?[] channels = new HubConnection[count];
        using Process process = Process.GetCurrentProcess();
        for (int round = 1; round <= 2; round++)
        {
            process.Refresh();
            int[] collections = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
            TimeSpan cpu = process.TotalProcessorTime;
            long allocated = GC.GetTotalAllocatedBytes();
            long before = process.WorkingSet64;
            try
            {
                await Burst.RunAsync($"connect-{round}", count, lanes, async (index, ct) =>
                {
                    HubConnection channel = traffic.CreateChannel(index);
                    channels[index] = channel;
                    await channel.StartAsync(ct);
                }, token);
                if (channels.Any(channel => channel?.State != HubConnectionState.Connected))
                    throw new InvalidOperationException("A channel disconnected during connection setup.");

                int[] distribution = traffic.ConnectionsByHost();
                if (distribution.Length != replicas || distribution.Sum() != count) throw new InvalidOperationException("Channel routing count mismatch.");
                if (count >= replicas && distribution.Contains(0))
                    throw new InvalidOperationException($"At least one Host received no channels: {string.Join('/', distribution)}.");

                // Prepare every invocation before starting the clock. A parallel loop can start
                // lanes slowly enough to hide overload when all clients report together.
                int[] status = new int[count];
                double[] lag = new double[count];
                double[] durations = new double[count];
                Stopwatch timer = new();
                TaskCompletionSource start = new(TaskCreationOptions.RunContinuationsAsynchronously);
                AgentHeartbeatReport report = hosts.Report(round);
                Task[] requests = Enumerable.Range(0, count).Select(InvokeAsync).ToArray();
                timer.Start();
                start.SetResult();
                await Task.WhenAll(requests);
                timer.Stop();
                Array.Sort(lag);
                Array.Sort(durations);
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    name = $"heartbeat-{round}", count, spreadMs, lagP95 = lag[count * 95 / 100], lagMax = lag[^1],
                    p50 = durations[count / 2], p95 = durations[count * 95 / 100], p99 = durations[count * 99 / 100],
                    drainMs = timer.Elapsed.TotalMilliseconds
                }));

                async Task InvokeAsync(int index)
                {
                    await start.Task;
                    double due = spreadMs * (double)index / count;
                    double delay = due - timer.Elapsed.TotalMilliseconds;
                    if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay), token);
                    double sent = timer.Elapsed.TotalMilliseconds;
                    lag[index] = sent - due;
                    status[index] = await traffic.SendOnChannelAsync(channels[index]!, index, report, token);
                    durations[index] = timer.Elapsed.TotalMilliseconds - sent;
                }

                int[] deferred = Enumerable.Range(0, count).Where(i => status[i] == 429).ToArray();
                Console.WriteLine(JsonSerializer.Serialize(new { round, replies = status.CountBy(x => x).ToDictionary() }));
                if (status.Any(code => code is not (204 or 429))) throw new InvalidOperationException("Unexpected heartbeat result.");
                if (deferred.Length > 0)
                    await Burst.RunAsync($"retry-{round}", deferred.Length, 16, async (offset, ct) =>
                    {
                        int i = deferred[offset];
                        if (await traffic.SendOnChannelAsync(channels[i]!, i, hosts.Report(round), ct) != 204)
                            throw new InvalidOperationException("Heartbeat retry failed.");
                    }, token);
                await hosts.VerifyHeartbeatsAsync(round, token);
                if (round == 2)
                {
                    await resources.RevokeAsync(traffic.Identities[0].AgentId, token);
                    if (await traffic.SendOnChannelAsync(channels[0]!, 0, hosts.Report(round + 1), token) != 401)
                        throw new InvalidOperationException("Revoked channel still accepted heartbeats.");
                    await traffic.ExpectRejectedChannelAsync(0, token);
                    await hosts.VerifyHeartbeatsAsync(round, token);
                }
                process.Refresh();
                int connected = channels.Count(c => c?.State == HubConnectionState.Connected);
                Console.WriteLine(JsonSerializer.Serialize(new { round, connected, distribution, lanes, before, process.WorkingSet64,
                    process.PeakWorkingSet64, cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds,
                    allocatedBytes = GC.GetTotalAllocatedBytes() - allocated, ThreadPool.ThreadCount,
                    collections = collections.Select((initial, generation) => GC.CollectionCount(generation) - initial).ToArray() }));
                if (connected != count) throw new InvalidOperationException("Unexpected channel loss.");
            }
            finally
            {
                await Task.WhenAll(channels.OfType<HubConnection>().Select(channel => channel.DisposeAsync().AsTask()));
                Array.Clear(channels);
            }
        }
    }
}
