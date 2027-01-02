using System.Text.Json.Serialization;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Contracts.Operations;

/// <summary>Versioned, allow-listed audit details; only explicitly approved fields are recorded.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(EventTimelineAccessed), "EventTimelineAccessed.v1")]
[JsonDerivedType(typeof(EventEvidenceAccessed), "EventEvidenceAccessed.v1")]
[JsonDerivedType(typeof(SpeedSettingsChanged), "SpeedSettingsChanged.v1")]
[JsonDerivedType(typeof(SpeedRetentionChanged), "SpeedRetentionChanged.v1")]
[JsonDerivedType(typeof(AuditRetentionChanged), "AuditRetentionChanged.v1")]
[JsonDerivedType(typeof(HostMetricRetentionChanged), "HostMetricRetentionChanged.v1")]
[JsonDerivedType(typeof(TelemetryRetentionChanged), "TelemetryRetentionChanged.v1")]
[JsonDerivedType(typeof(PingSettingsChanged), "PingSettingsChanged.v1")]
[JsonDerivedType(typeof(AgentReplayPolicyChanged), "AgentReplayPolicyChanged.v1")]
[JsonDerivedType(typeof(AgentInboxSettingsChanged), "AgentInboxSettingsChanged.v1")]
[JsonDerivedType(typeof(AgentInboxCleanupActivated), "AgentInboxCleanupActivated.v1")]
[JsonDerivedType(typeof(AgentPackageSourceChanged), "AgentPackageSourceChanged.v1")]
[JsonDerivedType(typeof(AgentPackageCatalogueRefreshed), "AgentPackageCatalogueRefreshed.v1")]
[JsonDerivedType(typeof(AgentPackageTrustInitialized), "AgentPackageTrustInitialized.v1")]
[JsonDerivedType(typeof(IntelligenceRevisionActivated), "IntelligenceRevisionActivated.v1")]
[JsonDerivedType(typeof(IntelligenceRevisionRevoked), "IntelligenceRevisionRevoked.v1")]
[JsonDerivedType(typeof(BaselineExceptionRecorded), "BaselineExceptionRecorded.v1")]
[JsonDerivedType(typeof(SigmaRuleStateChanged), "SigmaRuleStateChanged.v1")]
[JsonDerivedType(typeof(IntelligenceOfflineImported), "IntelligenceOfflineImported.v1")]
[JsonDerivedType(typeof(IntelligencePolicyChanged), "IntelligencePolicyChanged.v1")]
[JsonDerivedType(typeof(AdvisoryImportAbandoned), "AdvisoryImportAbandoned.v1")]
[JsonDerivedType(typeof(AdvisoryCredentialChanged), "AdvisoryCredentialChanged.v1")]
[JsonDerivedType(typeof(LineSettingsChanged), "LineSettingsChanged.v1")]
[JsonDerivedType(typeof(ServiceApproved), "ServiceApproved.v1")]
[JsonDerivedType(typeof(ServiceSourceChanged), "ServiceSourceChanged.v1")]
[JsonDerivedType(typeof(InstancePolicyChanged), "InstancePolicyChanged.v1")]
[JsonDerivedType(typeof(LogQuotaChanged), "LogQuotaChanged.v1")]
[JsonDerivedType(typeof(TraceQuotaChanged), "TraceQuotaChanged.v1")]
[JsonDerivedType(typeof(ServiceInstanceChanged), "ServiceInstanceChanged.v1")]
[JsonDerivedType(typeof(DeploymentLinkChanged), "DeploymentLinkChanged.v1")]
[JsonDerivedType(typeof(ServiceCollectionChanged), "ServiceCollectionChanged.v1")]
[JsonDerivedType(typeof(CollectorChanged), "CollectorChanged.v1")]
[JsonDerivedType(typeof(HealthTargetChanged), "HealthTargetChanged.v1")]
[JsonDerivedType(typeof(HealthNetworkPolicyChanged), "HealthNetworkPolicyChanged.v1")]
[JsonDerivedType(typeof(GroupChanged), "GroupChanged.v1")]
[JsonDerivedType(typeof(PublicationChanged), "PublicationChanged.v1")]
[JsonDerivedType(typeof(PublicationTemplateChanged), "PublicationTemplateChanged.v1")]
[JsonDerivedType(typeof(AgentRegistrationRecorded), "AgentRegistrationRecorded.v1")]
[JsonDerivedType(typeof(AgentVersionAssigned), "AgentVersionAssigned.v1")]
public abstract record OperationAuditDetails;

/// <summary>Records event timeline access without copying event payloads.</summary>
public sealed record EventTimelineAccessed(DateTimeOffset From, DateTimeOffset Until, Guid? GroupId, string? Source,
    int Page, int ItemCount, bool Exported) : OperationAuditDetails;

/// <summary>Records access to one evidence item without copying its contents.</summary>
public sealed record EventEvidenceAccessed(string Kind, Guid EvidenceId, Guid? DeviceId = null, Guid? AgentId = null) : OperationAuditDetails
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? From { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Until { get; init; }
}

/// <summary>Non-secret values in a central speed-test setting version.</summary>
public sealed record SpeedSettingsAuditValues(bool Automatic, int IntervalHours, int MaxMiB, int TimeoutSeconds);

/// <summary>Approved version 1 details for a committed speed-test setting change.</summary>
public sealed record SpeedSettingsChanged(
    SpeedSettingsAuditValues Previous, SpeedSettingsAuditValues Current,
    string PreviousVersion, string CurrentVersion) : OperationAuditDetails;

public sealed record SpeedRetentionChanged(int PreviousDays, int CurrentDays,
    string PreviousVersion, string CurrentVersion) : OperationAuditDetails;

public sealed record AuditRetentionChanged(int PreviousDays, int CurrentDays,
    string PreviousVersion, string CurrentVersion) : OperationAuditDetails;

public sealed record HostMetricRetentionChanged(int PreviousRawDays, int PreviousRollupDays,
    int CurrentRawDays, int CurrentRollupDays, string PreviousVersion, string CurrentVersion) : OperationAuditDetails;

public sealed record TelemetryRetentionChanged(int PreviousLogDays, int PreviousTraceDays,
    int CurrentLogDays, int CurrentTraceDays, string PreviousVersion, string CurrentVersion,
    int? PreviousMetricRawDays = null, int? PreviousMetricRollupDays = null,
    int? CurrentMetricRawDays = null, int? CurrentMetricRollupDays = null,
    int? PreviousHealthDays = null, int? CurrentHealthDays = null) : OperationAuditDetails;

public sealed record PingSettingsAuditValues(int IntervalSeconds, int TimeoutSeconds, int FailureThreshold, int SuccessThreshold, int MaxConcurrency,
    int? RawRetentionDays = null, int? RollupRetentionDays = null);
public sealed record PingSettingsChanged(PingSettingsAuditValues Previous, PingSettingsAuditValues Current,
    string PreviousVersion, string CurrentVersion) : OperationAuditDetails;

public sealed record AgentReplayPolicyChanged(AgentReplayPhase Previous, AgentReplayPhase Current,
    DateTimeOffset ActivatedAt, DateTimeOffset GraceUntil, DateTimeOffset? EnforcedAt,
    string PreviousVersion, string CurrentVersion) : OperationAuditDetails;

public sealed record AgentInboxSettingsChanged(int PreviousReplaySeconds, int PreviousRetentionDays,
    int CurrentReplaySeconds, int CurrentRetentionDays, string PreviousVersion, string CurrentVersion) : OperationAuditDetails;

public sealed record AgentInboxCleanupActivated(DateTimeOffset CutoverAt, DateTimeOffset LegacyRetainUntil,
    string PreviousVersion, string CurrentVersion) : OperationAuditDetails;

/// <summary>Records source setting changes without storing addresses or credentials.</summary>
public sealed record AgentPackageSourceChanged(string PreviousVersion, string CurrentVersion,
    bool AddressChanged, bool CredentialChanged) : OperationAuditDetails;

/// <summary>Records a manually requested catalogue refresh without source or credential contents.</summary>
public sealed record AgentPackageCatalogueRefreshed(int PackageCount, string SourceVersion) : OperationAuditDetails;

/// <summary>Records the fingerprint of an explicitly initialized publisher trust root.</summary>
public sealed record AgentPackageTrustInitialized(int RootVersion, string Sha256) : OperationAuditDetails;

public enum AgentRegistrationAction
{
    EnrollmentIssued = 1, AgentEnrolled, RotationStarted, RotationFinished, EnrollmentRevoked, AgentRevoked,
    DiagnosticCollectionRequested, RestartRequested, DiagnosticDownloaded
}
/// <summary>Records an Agent registration action without retaining credentials. AgentActor distinguishes Agent-initiated events.</summary>
public sealed record AgentRegistrationRecorded(AgentRegistrationAction Action, Guid? AgentId, bool AgentActor) : OperationAuditDetails
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DiagnosticId { get; init; }
}
/// <summary>Records an administrator's change to the Agent's assigned package.</summary>
public sealed record AgentVersionAssigned(Guid AgentId, Guid? PreviousPackageId, Guid? PackageId) : OperationAuditDetails;

/// <summary>Records an administrator's revision selection without copying source contents.</summary>
public sealed record IntelligenceRevisionActivated(Guid? PreviousRevisionId, Guid RevisionId, bool LargeReductionConfirmed, bool OfflineSourceConfirmed = false) : OperationAuditDetails;
public sealed record IntelligenceRevisionRevoked(Guid RevisionId) : OperationAuditDetails;
/// <summary>An administrator's bounded explanation for a baseline result; it does not change the result.</summary>
public sealed record BaselineExceptionRecorded(Guid SourceId, Guid RevisionId, string CheckId, string Reason) : OperationAuditDetails;
/// <summary>Records the rule test used for a change without retaining event content.</summary>
public sealed record SigmaRuleStateChanged(Guid TestId, bool Enabled) : OperationAuditDetails;
/// <summary>Records a manually supplied source snapshot without asserting its upstream authenticity.</summary>
public sealed record IntelligenceOfflineImported(Guid RevisionId) : OperationAuditDetails;

public sealed record IntelligencePolicyValues(bool Enabled, int UpdateIntervalSeconds, int StaleAfterSeconds, int MaximumBytes, int MaximumRecords, bool? IocDetectionEnabled = null);
public sealed record IntelligencePolicyChanged(IntelligencePolicyValues Previous, IntelligencePolicyValues Current, string PreviousVersion, string CurrentVersion) : OperationAuditDetails;

/// <summary>Records only the failed import identity; source data and credentials are excluded.</summary>
public sealed record AdvisoryImportAbandoned(Guid ImportId) : OperationAuditDetails;

/// <summary>Records only whether the centrally protected source credential is configured.</summary>
public sealed record AdvisoryCredentialChanged(bool Configured) : OperationAuditDetails;

public enum LineAuditAction { Channel = 1, Group = 2 }
/// <summary>Records LINE configuration changes without credentials or group identifiers.</summary>
public sealed record LineSettingsChanged(LineAuditAction Action, bool Enabled, bool AccessTokenChanged, bool ChannelSecretChanged) : OperationAuditDetails;

/// <summary>Approval references only the trusted source; names and credentials are not recorded.</summary>
public sealed record ServiceApproved(Guid? SourceId = null) : OperationAuditDetails;

public enum ServiceSourceAction { Issued = 1, Revoked = 2, CredentialRotated = 3 }
/// <summary>Records only the action; the credential and source name are never audited.</summary>
public sealed record ServiceSourceChanged(ServiceSourceAction Action) : OperationAuditDetails;

public sealed record InstancePolicyValues(int PerService, int Total);
public sealed record InstancePolicyChanged(InstancePolicyValues Previous, InstancePolicyValues Current,
    string PreviousVersion, string CurrentVersion) : OperationAuditDetails;
public sealed record LogQuotaAuditValues(int SourceRate, int SourceBurst, int GlobalRate, int GlobalBurst);
public sealed record LogQuotaChanged(LogQuotaAuditValues Previous, LogQuotaAuditValues Current,
    string PreviousVersion, string CurrentVersion) : OperationAuditDetails;
public sealed record TraceQuotaChanged(LogQuotaAuditValues Previous, LogQuotaAuditValues Current,
    string PreviousVersion, string CurrentVersion) : OperationAuditDetails;
public enum ServiceInstanceAction { Retired = 1, Restored = 2, Deleted = 3 }
public sealed record ServiceInstanceChanged(ServiceInstanceAction Action, Guid ServiceId) : OperationAuditDetails;
public enum DeploymentLinkAction { Created = 1, Ended = 2 }
/// <summary>Only resource identifiers are audited; the administrator's evidence text is excluded.</summary>
public sealed record DeploymentLinkChanged(DeploymentLinkAction Action, Guid DeviceId, Guid ServiceInstanceId) : OperationAuditDetails;
public enum ServiceCollectionAction { Stopped = 1, Resumed = 2, Archived = 3, Restored = 4, SourceRelinked = 5, ReportKeyRotated = 6, Deleted = 7 }
public sealed record ServiceCollectionChanged(ServiceCollectionAction Action) : OperationAuditDetails;
public enum CollectorAction { Registered = 1, RouteAdded = 2, RouteRemoved = 3 }
/// <summary>Records identifiers only, never credentials or arbitrary exporter text.</summary>
public sealed record CollectorChanged(CollectorAction Action, Guid MonitoringServiceId, Guid? SourceId) : OperationAuditDetails;

public enum HealthTargetAction { Created = 1, Updated = 2 }
public sealed record HealthTargetAuditValues(int IntervalSeconds, int TimeoutSeconds, int FailureThreshold, int RecoveryThreshold, bool Enabled);
/// <summary>Records non-secret settings and versions, never the endpoint or query string.</summary>
public sealed record HealthTargetChanged(HealthTargetAction Action, Guid ServiceId, HealthTargetAuditValues? Previous,
    HealthTargetAuditValues Current, string PreviousVersion, string CurrentVersion, bool EndpointChanged) : OperationAuditDetails;
/// <summary>References immutable network policy revisions without duplicating address ranges in the audit feed.</summary>
public sealed record HealthNetworkPolicyChanged(long PreviousGeneration, long CurrentGeneration,
    string PreviousVersion, string CurrentVersion) : OperationAuditDetails;

public enum GroupAction { Created = 1, Updated = 2, Deleted = 3, DevicesChanged = 4, ServicesChanged = 5 }
/// <summary>Records a group operation without names, addresses or service metadata.</summary>
public sealed record GroupChanged(GroupAction Action, int Added, int Removed) : OperationAuditDetails;

public enum PublicationResourceKind { Device = 1, Service = 2, Group = 3 }
/// <summary>Records publication changes without retaining names or addresses.</summary>
public sealed record PublicationChanged(PublicationResourceKind ResourceKind, bool PreviousPublic, bool CurrentPublic, bool NameChanged, bool TemplateChanged = false, bool PolicyChanged = false) : OperationAuditDetails;

public enum PublicationTemplateAction { Created = 1, Updated = 2, DefaultChanged = 3, Retired = 4, DefaultCleared = 5 }
/// <summary>Records template operations without storing names or device addresses.</summary>
public sealed record PublicationTemplateChanged(PublicationTemplateAction Action, int AffectedDevices) : OperationAuditDetails;

/// <summary>Trusted producer metadata and allow-listed details for one operation.</summary>
public sealed record OperationAudit(Guid ActorId, Guid ResourceId, DateTimeOffset OccurredAt, OperationAuditDetails Details);

/// <summary>Stable work type for forwarding a committed operation audit event.</summary>
public static class OperationAuditWork
{
    public const string Kind = "operation-audit.write.v1";
}

/// <summary>A bounded Administrator query of non-secret operation audit events.</summary>
public sealed record OperationAuditQuery(DateTimeOffset From, DateTimeOffset To, int Page = 1);

/// <summary>An event with supported typed details; null details mean an unsupported or invalid stored event.</summary>
public sealed record OperationAuditEntry(DateTimeOffset OccurredAt, Guid ActorId, Guid ResourceId, SpeedSettingsChanged? SpeedSettings, PingSettingsChanged? PingSettings = null, AgentReplayPolicyChanged? AgentReplayPolicy = null, ServiceApproved? ServiceApproval = null, ServiceSourceChanged? ServiceSource = null, GroupChanged? Group = null, InstancePolicyChanged? InstancePolicy = null, ServiceInstanceChanged? ServiceInstance = null, ServiceCollectionChanged? ServiceCollection = null, LogQuotaChanged? LogQuota = null, TraceQuotaChanged? TraceQuota = null, CollectorChanged? Collector = null, HealthTargetChanged? HealthTarget = null, HealthNetworkPolicyChanged? HealthNetworkPolicy = null, SpeedRetentionChanged? SpeedRetention = null, AgentInboxSettingsChanged? AgentInboxSettings = null, AgentInboxCleanupActivated? AgentInboxActivation = null, AgentPackageSourceChanged? AgentPackageSource = null, AgentPackageCatalogueRefreshed? AgentPackageCatalogue = null, AgentPackageTrustInitialized? AgentPackageTrust = null, PublicationChanged? Publication = null, PublicationTemplateChanged? PublicationTemplate = null, DeploymentLinkChanged? DeploymentLink = null, IntelligenceRevisionActivated? IntelligenceRevision = null, IntelligencePolicyChanged? IntelligencePolicy = null, AdvisoryImportAbandoned? AdvisoryImport = null, AdvisoryCredentialChanged? AdvisoryCredential = null, IntelligenceRevisionRevoked? IntelligenceRevocation = null, IntelligenceOfflineImported? IntelligenceOfflineImport = null, SigmaRuleStateChanged? SigmaRuleState = null, BaselineExceptionRecorded? BaselineException = null, LineSettingsChanged? LineSettings = null, AuditRetentionChanged? AuditRetention = null, HostMetricRetentionChanged? HostMetricRetention = null, TelemetryRetentionChanged? TelemetryRetention = null, EventTimelineAccessed? EventTimeline = null, EventEvidenceAccessed? EventEvidence = null, AgentRegistrationRecorded? AgentRegistration = null, AgentVersionAssigned? AgentAssignment = null);

/// <summary>A bounded page of operation audit events.</summary>
public sealed record OperationAuditPage(IReadOnlyList<OperationAuditEntry> Items, int Page, bool HasMore, bool LimitReached);


public static class OperationAuditQueryValidation
{
    public static bool Valid(OperationAuditQuery query) => query.From.Offset == TimeSpan.Zero && query.To.Offset == TimeSpan.Zero &&
        query.To > query.From && query.To - query.From <= TimeSpan.FromDays(31) && query.Page is >= 1 and <= 1000;
}
