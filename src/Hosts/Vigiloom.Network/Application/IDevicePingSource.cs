using Vigiloom.Contracts.Resources;

namespace Vigiloom.Network.Application;

/// <summary>Provides Network with its current Ping targets from Resources.</summary>
public interface IDevicePingSource : IDeviceContextSource
{
    IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync(CancellationToken token, Guid? deviceId = null);
    Task<bool> IsCurrentAsync(Guid id, byte[] version, string target, CancellationToken token);
    Task<bool[]> GetCurrentAsync(IReadOnlyList<PingTargetVerification> targets, CancellationToken token) =>
        Task.WhenAll(targets.Select(target => IsCurrentAsync(target.DeviceId, target.Version, target.Target, token)));
}
