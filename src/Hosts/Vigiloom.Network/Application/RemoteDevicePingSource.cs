using System.Net;
using System.Net.Http.Json;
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
        await foreach (PingDeviceSnapshot? item in response.Content.ReadFromJsonAsAsyncEnumerable<PingDeviceSnapshot>(cancellationToken: token))
            if (item is not null && (deviceId is null || item.Id == deviceId)) yield return item;
    }

    public async Task<bool> IsCurrentAsync(Guid id, byte[] version, string target, CancellationToken token)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, "internal/v1/ping-targets/verify?statusOnly=true")
        {
            Content = JsonContent.Create(new PingTargetVerification(id, version, target))
        };
        using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public async Task<bool[]> GetCurrentAsync(IReadOnlyList<PingTargetVerification> targets, CancellationToken token)
    {
        if (targets.Count == 1)
        {
            PingTargetVerification target = targets[0];
            return [await IsCurrentAsync(target.DeviceId, target.Version, target.Target, token)];
        }

        using HttpRequestMessage request = new(HttpMethod.Post, "internal/v1/ping-targets/verify-batch")
        {
            Content = JsonContent.Create(targets)
        };
        using HttpResponseMessage response = await client.SendAsync(request, token);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed)
        {
            // Resources may still be running a previous version during a rolling update.
            response.Dispose();
            return await Task.WhenAll(targets.Select(target => IsCurrentAsync(target.DeviceId, target.Version, target.Target, token)));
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
