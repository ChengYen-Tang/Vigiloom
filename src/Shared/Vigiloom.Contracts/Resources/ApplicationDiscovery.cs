namespace Vigiloom.Contracts.Resources;

/// <summary>Identity metadata observed by an authenticated telemetry receiver.</summary>
public sealed record ApplicationObservation(Guid SourceId, string ServiceKey, string Environment, string DisplayName, string ServiceNamespace);
public sealed record ApplicationSourceStatus(bool Active, string? Name, bool IsSelf = false, bool InUse = false);
public enum ApplicationObservationStatus { Recorded, AlreadyApproved, CapacityReached }
public sealed record ApplicationApproved(Guid ServiceId, Guid SourceId, string ServiceKey, string Environment,
    string DisplayName, string ServiceNamespace, DateTimeOffset ApprovedAt, byte[] Version, bool CreateSource = false);
public sealed record ApplicationApprovalAudit(Guid ActorId, Guid ServiceId, Guid SourceId, DateTimeOffset OccurredAt);
/// <summary>Registers an application identity chosen by an administrator.</summary>
public sealed record RegisterApplicationRequest(Guid? SourceId, string ServiceKey, string Environment,
    string DisplayName, string ServiceNamespace, Guid ActorId);
/// <summary>Result of registering an application identity.</summary>
public sealed record RegisterApplicationResult(Guid ServiceId, bool Created);
public sealed record ApplicationStateChange(string Version, string Action, Guid ActorId, Guid? SourceId = null);
public enum ApplicationStateChangeStatus { Updated, NotFound, Conflict, SourceUnavailable }
public sealed record ApplicationStateChanged(Guid ServiceId, DateTimeOffset? StoppedAt, DateTimeOffset? ArchivedAt, byte[] Version);
public sealed record ApplicationStateAudit(Guid ActorId, Guid ServiceId, string Action, DateTimeOffset OccurredAt);
