namespace Vigiloom.Contracts.Agent.Integrity;

public sealed record IntegrityOwner(Guid AgentId, Guid DeviceId, long DeviceGeneration);
public enum IntegrityStageResult { Accepted = 1, Conflict = 2, Expired = 3, CapacityExceeded = 4, SnapshotTooLarge = 5 }
public enum IntegrityCompletion { Complete = 1, Partial = 2, Rejected = 3, Expired = 4 }
