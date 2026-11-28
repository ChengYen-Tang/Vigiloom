namespace Vigiloom.Contracts.Services;

public enum InstanceChangeStatus { Updated, NotFound, Conflict, Busy }

public enum CollectorChangeStatus { Updated, NotFound, Conflict, SourceUnavailable, LimitReached }

public sealed record CollectorChangeResult(CollectorChangeStatus Status, Guid? CollectorId = null);

public enum HealthTargetStatus { Saved, NotFound, Conflict, Unavailable, Invalid, LimitReached }

public sealed record HealthTargetResult(HealthTargetStatus Status, HealthTargetSnapshot? Target = null);

public sealed record CollectorCounter(string Metric, string Series, string Value, ulong StartedAtUnixNano,
    DateTimeOffset MeasuredAt, DateTimeOffset ReceivedAt);

public sealed record CollectorFailureActivity(string Metric, FailureObservation Observation, ulong? From, ulong? Through);

public sealed record CollectorCounterPage(string Exporter, string Instance, DateTimeOffset Through,
    DateTimeOffset? MonitoringSourceRevokedAt, DateTimeOffset? TargetSourceRevokedAt, DateTimeOffset? ServiceStoppedAt, DateTimeOffset? InstanceRetiredAt,
    IReadOnlyList<CollectorCounter> Counters, IReadOnlyList<CollectorFailureActivity> Failures, bool Incomplete);

public sealed record ReceptionRejectionCount(byte Kind, long Count, DateTimeOffset? FirstRecordedAt, DateTimeOffset? LastRecordedAt,
    byte? ExampleIngress, Guid? ExampleSourceId, string? ExampleSourceName);

public enum FailureObservation { Unknown, Stale, Increased, Unchanged }

public sealed record SourceCredentialIssue(Guid SourceId, string Secret);

public enum SourceRotationStatus { Rotated, NotFound, Revoked, Conflict }

public sealed record SourceRotationResult(SourceRotationStatus Status, string? Credential = null);
