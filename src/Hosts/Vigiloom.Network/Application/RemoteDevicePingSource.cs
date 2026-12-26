using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using Vigiloom.Contracts.Resources;

namespace Vigiloom.Network.Application;

/// <summary>Reads the resource service over its internal API; the SQL transaction is local to network monitoring.</summary>
public sealed class RemoteDevicePingSource(HttpClient client) : IDevicePingSource
{
    public async IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync([EnumeratorCancellation] CancellationToken token, Guid? deviceId = null)
    {
        string path = deviceId is { } id ? $"internal/v1/ping-targets?deviceId={id:D}" : "internal/v1/ping-targets";
        using HttpResponseMessage response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await foreach (PingDeviceSnapshot item in ReadResponseAsync(response, deviceId, false, Timeout.InfiniteTimeSpan, token)) yield return item;
    }

    public async Task<string?> ReadCatalogAsync(string? revision,
        Func<IAsyncEnumerable<PingDeviceSnapshot>, CancellationToken, Task<bool>> apply, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "internal/v1/ping-targets?conditional=true");
        if (revision is not null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(revision));
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        string? received = response.Headers.ETag?.ToString();
        if (response.StatusCode == HttpStatusCode.NotModified && revision is not null && revision == received) return revision;

        response.EnsureSuccessStatusCode();
        bool applied = await apply(ReadResponseAsync(response, null, received is not null, client.Timeout, token), token);
        return applied ? received : null;
    }

    private static async IAsyncEnumerable<PingDeviceSnapshot> ReadResponseAsync(HttpResponseMessage response, Guid? deviceId, bool requireComplete, TimeSpan readTimeout,
        [EnumeratorCancellation] CancellationToken token)
    {
        using CancellationTokenSource? readDeadline = readTimeout == Timeout.InfiniteTimeSpan ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        IAsyncEnumerable<PingDeviceSnapshot?> items = response.Content.ReadFromJsonAsAsyncEnumerable<PingDeviceSnapshot>(
            cancellationToken: readDeadline?.Token ?? token);
        await using IAsyncEnumerator<PingDeviceSnapshot?> reader = items.GetAsyncEnumerator();
        while (true)
        {
            ValueTask<bool> next = reader.MoveNextAsync();
            bool waitingForRead = readDeadline is not null && !next.IsCompleted;
            if (waitingForRead) readDeadline!.CancelAfter(readTimeout);
            if (!await next) yield break;
            // Time spent applying a batch to Network's database isn't time waiting for Resources.
            if (waitingForRead) readDeadline!.CancelAfter(Timeout.InfiniteTimeSpan);
            PingDeviceSnapshot? item = reader.Current;
            if (item is null && requireComplete) throw new InvalidDataException("The Ping catalog contains an empty device.");
            if (item is not null && (deviceId is null || item.Id == deviceId)) yield return item;
        }
    }

    internal int JoinMilliseconds { get; init; } = 1;
    private readonly SemaphoreSlim direct = new(2, 2);
    private readonly Lock gate = new();
    private Verification? pending;

    private sealed class Verification(CancellationToken token)
    {
        public CancellationToken Token { get; } = token;
        public List<PingTargetVerification> Targets { get; } = new(PingTargetVerification.MaximumBatchSize);
        public TaskCompletionSource<bool[]> Results { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task<bool> IsCurrentAsync(Guid id, byte[] version, string target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        PingTargetVerification check = new(id, version, target);
        if (direct.Wait(0))
        {
            try { return await VerifySingleAsync(check, token); }
            finally { direct.Release(); }
        }

        // Only join callers sharing cancellation, before sending any of their checks.
        Verification batch;
        int position;
        lock (gate)
        {
            if (pending is null || pending.Token != token) pending = new(token);
            batch = pending;
            position = batch.Targets.Count;
            batch.Targets.Add(check);
            if (batch.Targets.Count == PingTargetVerification.MaximumBatchSize) pending = null;
        }
        if (position == 0)
        {
            bool acquired = await direct.WaitAsync(JoinMilliseconds);
            lock (gate)
                if (pending == batch) pending = null;
            try
            {
                token.ThrowIfCancellationRequested();
                batch.Results.SetResult(await GetCurrentAsync(batch.Targets, token));
            }
            catch (OperationCanceledException ex) { batch.Results.SetCanceled(ex.CancellationToken); }
            catch (Exception ex) { batch.Results.SetException(ex); }
            finally { if (acquired) direct.Release(); }
        }
        return (await batch.Results.Task)[position];
    }

    private async Task<bool> VerifySingleAsync(PingTargetVerification check, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "internal/v1/ping-targets/verify?statusOnly=true")
        {
            Content = JsonContent.Create(check)
        };
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public async Task<DeviceMonitoringContext?> VerifyAsync(PingTargetVerification target, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync("internal/v1/ping-targets/verify", target, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DeviceMonitoringContext>(cancellationToken: token)
            ?? throw new InvalidOperationException("The resource service returned an empty device context.");
    }

    public async Task<bool[]> GetCurrentAsync(IReadOnlyList<PingTargetVerification> targets, CancellationToken token)
    {
        if (targets.Count == 1) return [await VerifySingleAsync(targets[0], token)];

        using HttpRequestMessage request = new(HttpMethod.Post, "internal/v1/ping-targets/verify-batch")
        {
            Content = JsonContent.Create(targets)
        };
        using HttpResponseMessage response = await client.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            // Resources may still be running a previous version during a rolling update.
            response.Dispose();
            return await Task.WhenAll(targets.Select(target => VerifySingleAsync(target, token)));
        }
        response.EnsureSuccessStatusCode();
        int[] positions = await response.Content.ReadFromJsonAsync<int[]>(cancellationToken: token)
            ?? throw new InvalidOperationException("The resource service returned an empty Ping verification response.");
        bool[] current = new bool[targets.Count];
        foreach (int position in positions)
        {
            if ((uint)position >= (uint)current.Length)
                throw new InvalidOperationException("The resource service returned an invalid Ping verification position.");
            current[position] = true;
        }
        return current;
    }

    public async Task<DeviceMonitoringContext> GetContextAsync(Guid id, CancellationToken token) =>
        await client.GetFromJsonAsync<DeviceMonitoringContext>($"internal/v1/devices/{id:D}/monitoring-context", token)
        ?? throw new InvalidOperationException("The resource service returned an empty device context.");
}
