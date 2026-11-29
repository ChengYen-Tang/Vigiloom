using Vigiloom.Contracts.Resources;

namespace Vigiloom.Security;

/// <summary>Reads device eligibility from the Resources service.</summary>
public interface IDeviceAgentSource
{
    Task<DeviceAgentState?> GetAsync(Guid deviceId, CancellationToken token);
}
