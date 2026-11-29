namespace Vigiloom.Contracts.Agent.Inventory;

public sealed record InventoryOwner(Guid AgentId, Guid DeviceId, long DeviceGeneration);
public enum InventoryStageResult { Accepted = 1, Conflict = 2, Expired = 3, CapacityExceeded = 4, SnapshotTooLarge = 5 }
