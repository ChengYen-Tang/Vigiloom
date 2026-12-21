namespace Vigiloom.Contracts.Services;

public enum InstanceChangeStatus { Updated, NotFound, Conflict, Busy }



public enum HealthTargetStatus { Saved, NotFound, Conflict, Unavailable, Invalid, LimitReached }

public sealed record HealthTargetResult(HealthTargetStatus Status, HealthTargetSnapshot? Target = null);

public sealed record ReceptionRejectionCount(byte Kind, long Count, DateTimeOffset? FirstRecordedAt, DateTimeOffset? LastRecordedAt,
    byte? ExampleIngress);

public enum FailureObservation { Unknown, Stale, Increased, Unchanged }



public enum ReportKeyRotationStatus { Rotated, NotFound, Revoked, Conflict }

public sealed record ReportKeyRotationResult(ReportKeyRotationStatus Status, string? Credential = null);
