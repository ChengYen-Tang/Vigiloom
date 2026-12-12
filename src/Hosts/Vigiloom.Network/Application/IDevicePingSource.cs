using Vigiloom.Contracts.Resources;

namespace Vigiloom.Network.Application;

/// <summary>Provides Network with its current Ping targets from Resources.</summary>
public interface IDevicePingSource : IDeviceContextSource
{
    IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync(CancellationToken token, Guid? deviceId = null);

    /// <summary>Applies a changed catalog. The consumer reports success only after reading and applying every device.</summary>
    async Task<string?> ReadCatalogAsync(string? revision,
        Func<IAsyncEnumerable<PingDeviceSnapshot>, CancellationToken, Task<bool>> apply, CancellationToken token)
    {
        await apply(ReadEnabledAsync(token), token);
        return null;
    }

    Task<bool> IsCurrentAsync(Guid id, byte[] version, string target, CancellationToken token);
    async Task<DeviceMonitoringContext?> VerifyAsync(PingTargetVerification target, CancellationToken token) =>
        await IsCurrentAsync(target.DeviceId, target.Version, target.Target, token)
            ? await GetContextAsync(target.DeviceId, token)
            : null;

    Task<bool[]> GetCurrentAsync(IReadOnlyList<PingTargetVerification> targets, CancellationToken token) =>
        Task.WhenAll(targets.Select(target => IsCurrentAsync(target.DeviceId, target.Version, target.Target, token)));
}
