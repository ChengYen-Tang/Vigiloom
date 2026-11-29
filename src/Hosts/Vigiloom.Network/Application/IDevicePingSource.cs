using Vigiloom.Contracts.Resources;

namespace Vigiloom.Network.Application;

/// <summary>Provides Network with its current Ping targets from Resources.</summary>
public interface IDevicePingSource : IDeviceContextSource
{
    IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync(CancellationToken token);
    Task<bool> IsCurrentAsync(Guid id, byte[] version, string target, CancellationToken token);
}
