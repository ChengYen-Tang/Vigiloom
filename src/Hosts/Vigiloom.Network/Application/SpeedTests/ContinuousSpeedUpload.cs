using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using NetPace.Core;

namespace Vigiloom.Network.Application.SpeedTests;

// Each lane sends its next request as soon as its preceding response succeeds.
// A lane never claims work from another lane or a shared task queue.
internal static class ContinuousSpeedUpload
{
    private const int InitialBytes = 100_000;
    private const int MinimumBytes = 50_000;
    private const int MaximumBytes = 4 * 1024 * 1024;
    private const int SampleMilliseconds = 500;

    internal static async Task<SpeedPhaseResult> RunAsync(
        HttpClient client, IServer server, SpeedTrafficBudget budget, int maxMiB, int targetMilliseconds,
        double phaseDeadlineSeconds, int maxConnections, Action<double?> update, CancellationToken deadline)
    {
        using CancellationTokenSource phase = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        phase.CancelAfter(TimeSpan.FromSeconds(phaseDeadlineSeconds));
        Uri endpoint;
        try { endpoint = await ResolveEndpointAsync(client, new Uri(server.Url), phase.Token); }
        catch (OperationCanceledException) when (phase.IsCancellationRequested && !deadline.IsCancellationRequested)
        {
            return new(0, 0, 1, true);
        }

        using CancellationTokenSource transfer = CancellationTokenSource.CreateLinkedTokenSource(phase.Token);
        transfer.CancelAfter(TimeSpan.FromMilliseconds(targetMilliseconds));
        Stopwatch clock = Stopwatch.StartNew();
        long before = budget.BytesSent;
        long phaseLimit = Math.Max(1, maxMiB / 2) * 1024L * 1024L;
        object gate = new();
        long assigned = 0, confirmed = 0;
        int failed = 0, active = 0;
        string? firstFailure = null;
        List<(long Bytes, long Milliseconds)> samples = new();

        async Task LaneAsync(int index)
        {
            try
            {
                // Start four connections; add lanes during ramp-up when measured
                // throughput warrants them, without exceeding the configured limit.
                if (index >= 4)
                {
                    int allowed = 4;
                    while (clock.ElapsedMilliseconds < targetMilliseconds / 2 && index >= allowed)
                    {
                        await Task.Delay(SampleMilliseconds, transfer.Token);
                        allowed = SpeedMeasurementMath.NextDownloadConcurrency(4, 1,
                            Interlocked.Read(ref confirmed), clock.ElapsedMilliseconds);
                    }
                    if (index >= allowed) return;
                }
                Interlocked.Increment(ref active);
                try
                {
                    while (!transfer.IsCancellationRequested)
                    {
                        int size;
                        lock (gate)
                        {
                            long remaining = phaseLimit - assigned;
                            if (remaining <= 0) break;
                            long elapsed = Math.Max(1, clock.ElapsedMilliseconds);
                            double estimate = confirmed == 0 ? InitialBytes :
                                Math.Clamp((double)confirmed * 1000 / elapsed / Math.Max(1, Volatile.Read(ref active)), MinimumBytes, MaximumBytes);
                            size = (int)Math.Min(remaining, estimate);
                            assigned += size;
                        }
                        try
                        {
                            using UploadContent content = new(size);
                            using HttpResponseMessage response = await client.PostAsync(endpoint, content, transfer.Token);
                            response.EnsureSuccessStatusCode();
                            Interlocked.Add(ref confirmed, size);
                        }
                        catch (OperationCanceledException) when (transfer.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
                        {
                            Interlocked.CompareExchange(ref firstFailure, ex is HttpRequestException { StatusCode: { } status }
                                ? $"HTTP {(int)status}" : ex.GetType().Name, null);
                            Interlocked.Increment(ref failed);
                            break;
                        }
                    }
                }
                finally { Interlocked.Decrement(ref active); }
            }
            catch (OperationCanceledException) when (transfer.IsCancellationRequested) { }
        }

        Task? workers = Task.WhenAll(Enumerable.Range(0, Math.Max(1, maxConnections)).Select(LaneAsync));
        long lastTime = 0, lastBytes = 0;
        SpeedStability stability = new();
        bool stable = false;
        bool stoppedAtTarget = false;
        try
        {
            while (!workers.IsCompleted && !transfer.IsCancellationRequested)
            {
                try { await Task.WhenAny(workers, Task.Delay(SampleMilliseconds, transfer.Token)); }
                catch (OperationCanceledException) when (transfer.IsCancellationRequested) { }
                if (transfer.IsCancellationRequested) break;
                RecordSample();
                stable = stability.Record(lastTime, budget.BytesSent - before) && lastBytes > 0;
                if (stable) break;
            }
        }
        finally
        {
            stoppedAtTarget = transfer.IsCancellationRequested && !phase.IsCancellationRequested;
            transfer.Cancel();
            await workers;
        }
        if (!stable) RecordSample();
        deadline.ThrowIfCancellationRequested();
        long elapsedMilliseconds = stoppedAtTarget ? targetMilliseconds : Math.Min(clock.ElapsedMilliseconds, targetMilliseconds);
        bool timedOut = phase.IsCancellationRequested && !deadline.IsCancellationRequested;
        return new(Math.Max(0, budget.BytesSent - before), elapsedMilliseconds, Volatile.Read(ref failed), timedOut, stable, firstFailure);

        void RecordSample()
        {
            long now = Math.Min(clock.ElapsedMilliseconds, targetMilliseconds);
            long current = Interlocked.Read(ref confirmed);
            long duration = now - lastTime;
            long bytes = current - lastBytes;
            if (duration <= 0) return;
            lastTime = now;
            lastBytes = current;
            samples.Add((bytes, duration));
            if (samples.Any(sample => sample.Bytes > 0)) update(SpeedMeasurementMath.CalculateTrimmedRate(samples));
        }
    }

    private static async Task<Uri> ResolveEndpointAsync(HttpClient client, Uri endpoint, CancellationToken token)
    {
        for (int hop = 0; hop < 5; hop++)
        {
            using ByteArrayContent content = new([]);
            using HttpResponseMessage response = await client.PostAsync(endpoint, content, token);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                endpoint = new Uri(endpoint, location);
                continue;
            }
            // Some legacy endpoints reject an empty probe while accepting upload bodies.
            // Let the measured request establish whether the endpoint actually works.
            return endpoint;
        }
        throw new HttpRequestException("Upload endpoint exceeded redirect limit.");
    }

    private sealed class UploadContent(int length) : HttpContent
    {
        private static readonly byte[] Payload = RandomNumberGenerator.GetBytes(64 * 1024);
        protected override bool TryComputeLength(out long size) { size = length; return true; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            int remaining = length;
            while (remaining > 0)
            {
                int count = Math.Min(remaining, Payload.Length);
                await stream.WriteAsync(Payload.AsMemory(0, count), token);
                remaining -= count;
            }
        }
    }
}
