namespace Vigiloom.HostMonitoring.Application;

public enum BatchReceiptStatus { Accepted, AlreadyAccepted, Invalid, Unauthorized, Conflict, CapacityExceeded, ClockUncertain, Expired, TimestampAhead, RateLimited, LogBatchTooLarge, InventorySnapshotTooLarge }
public readonly record struct BatchReceiptResult(BatchReceiptStatus Status, TimeSpan? RetryAfter = null)
{
    public static implicit operator BatchReceiptResult(BatchReceiptStatus status) => new(status);
}
public enum AgentIdentityStatus { Success, Invalid, Conflict, NotFound }
public enum AgentUpdateResultStatus { Success, Invalid, Unauthorized, Conflict }
