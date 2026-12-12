namespace Vigiloom.Contracts.Agent;

/// <summary>Identifies an Agent batch retained by Host for security processing.</summary>
public sealed record HostSecurityBatchReady(Guid AgentId, Guid BatchId, Guid DeviceId, long DeviceGeneration, string Kind);

/// <summary>References a bounded group of inventory chunks in the Host service.</summary>
public sealed record HostInventoryDelivery(Guid AgentId, Guid DeviceId, long DeviceGeneration)
{
    public const int MaximumChunks = 8;
}

/// <summary>One unchanged Agent chunk fetched by Security from Host.</summary>
public sealed record HostInventoryPayload(Guid BatchId, byte[] Payload);
