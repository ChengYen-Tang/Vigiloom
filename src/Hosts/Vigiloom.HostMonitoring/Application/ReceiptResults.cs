namespace Vigiloom.HostMonitoring.Application;

public enum BatchReceiptStatus { Accepted, AlreadyAccepted, Invalid, Unauthorized, Conflict, Unavailable, ClockUncertain, Expired, TimestampAhead, InventorySnapshotTooLarge }
public enum AgentIdentityStatus { Success, Invalid, Conflict, NotFound }
public enum AgentUpdateResultStatus { Success, Invalid, Unauthorized, Conflict }
