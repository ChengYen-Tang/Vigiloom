namespace Vigiloom.Contracts.Resources;

/// <summary>Prompt network monitoring to refresh this device from the resource service.</summary>
public sealed record NetworkDeviceChanged(Guid DeviceId, byte[] Version);

/// <summary>Prompt agent management to refresh this device from the resource service.</summary>
public sealed record AgentDeviceChanged(Guid DeviceId, byte[] Version);

/// <summary>Identifies the deleted device and a batch of its former Agent identities.</summary>
public sealed record DeviceDeleted(Guid DeviceId, Guid[] AgentIds);
