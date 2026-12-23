namespace Vigiloom.Contracts.Resources;

/// <summary>Identity metadata observed by an authenticated telemetry receiver.</summary>
public sealed record ApplicationObservation(string ServiceKey, string Environment, string DisplayName, string ServiceNamespace);
public enum ApplicationObservationStatus { Recorded, AlreadyApproved }
public sealed record ApplicationApproved(Guid ServiceId, bool IsSelf, string ServiceKey, string Environment,
    string DisplayName, string ServiceNamespace, DateTimeOffset ApprovedAt, byte[] Version);
public sealed record ApplicationApprovalAudit(Guid ActorId, Guid ServiceId, DateTimeOffset OccurredAt);
/// <summary>Registers an application identity chosen by an administrator.</summary>
public sealed record RegisterApplicationRequest(string ServiceKey, string Environment,
    string DisplayName, string ServiceNamespace, Guid ActorId);
/// <summary>Result of registering an application identity.</summary>
public sealed record RegisterApplicationResult(Guid ServiceId, bool Created);
public sealed record ApplicationStateChange(string Version, string Action, Guid ActorId);
public enum ApplicationStateChangeStatus { Updated, NotFound, Conflict }
public sealed record ApplicationStateChanged(Guid ServiceId, DateTimeOffset? StoppedAt, DateTimeOffset? ArchivedAt, byte[] Version);
public sealed record ApplicationDeleted(Guid ServiceId);
public sealed record ApplicationHistoryDeleted(Guid ServiceId, Guid[] InstanceIds, Guid[] HealthTargetIds);
public sealed record ApplicationStateAudit(Guid ActorId, Guid ServiceId, string Action, DateTimeOffset OccurredAt);
