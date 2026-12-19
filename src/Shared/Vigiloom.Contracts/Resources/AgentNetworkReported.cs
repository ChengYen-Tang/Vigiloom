using Vigiloom.Contracts.Devices;

namespace Vigiloom.Contracts.Resources;

public sealed record AgentNetworkReported(Guid DeviceId, Guid AgentId, long DeviceGeneration, long Generation);
public sealed record NetworkInventorySnapshot(long Generation, NetworkAdapterInfo[] Adapters);
