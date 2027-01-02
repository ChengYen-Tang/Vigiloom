namespace Vigiloom.Contracts.Operations;

/// <summary>Safe, bounded metadata from a single owning audit source.</summary>
public enum AuditFeedSource { Accounts = 1, ApiCredentials = 2, Devices = 3, AgentIdentity = 4, AgentSettings = 5, Scheduling = 6, AgentQueueCapacity = 7, AgentMetricSettings = 8, HostLogSources = 9, InventorySettings = 10, HostMetricThresholds = 11 }

public enum AuditFeedAction
{
    Unknown, AccountCreated, AccountRenamed, AccountRoleChanged, AccountDeleted, PasswordResetIssued,
    PasswordResetCompleted, PasswordChanged, TwoFactorEnrollmentStarted, TwoFactorEnabled, TwoFactorDisabled,
    TwoFactorResetByAdministrator, InitialAdministratorCreated, LocalAdministratorRecovery,
    ApiCredentialIssued, ApiCredentialRevoked,
    DeviceCreated, DeviceUpdated, DeviceArchived, DeviceRestored,
    EnrollmentIssued, EnrollmentRevoked, AgentEnrolled, AgentRevoked, RotationStarted, RotationFinished,
    AgentSettingsChanged, ScheduleSettingsChanged, JobDeleteRequested, JobRequeueRequested, JobEnqueueRequested,
    RecurringJobRemoveRequested, RecurringJobTriggerRequested, AgentQueueCapacityChanged, AgentMetricSettingsChanged,
    HostLogSourceCreated, HostLogSourceUpdated, HostLogSourceRetired, InventorySettingsChanged, HostMetricThresholdChanged,
    AgentVersionAssigned, AgentVersionAssignmentCancelled, DeviceDeleted,
    AgentDiagnosticCollectionRequested, AgentRestartRequested, AgentDiagnosticDownloaded
}

public enum AuditFeedOutcome { Unknown, Recorded, Started, Accepted, Pending, Rejected }
public sealed record AgentSettingsAuditDetails(int? HeartbeatSeconds, int? SettingsPollSeconds, int? BatchIntervalSeconds,
    int EffectiveHeartbeatSeconds, int EffectiveSettingsPollSeconds, int EffectiveBatchIntervalSeconds, string Revision, string Version)
{
    public Agent.AgentFeatureOverrides? Features { get; init; }
    public Agent.AgentFeatures? EffectiveFeatures { get; init; }
}
public sealed record AgentQueueCapacityAuditDetails(long? PayloadBytes, int? BatchCount, long EffectivePayloadBytes,
    int EffectiveBatchCount, string Revision, string Version);
public sealed record AgentMetricSettingsAuditDetails(int? HostIntervalSeconds, int? ProcessIntervalSeconds,
    int EffectiveHostIntervalSeconds, int EffectiveProcessIntervalSeconds, string Revision, string Version,
    int? CpuMillisecondsPerMinute = null, int EffectiveCpuMillisecondsPerMinute = 3000,
    int? WorkingSetLimitMiB = null, int EffectiveWorkingSetLimitMiB = 512,
    int? ProcessCollectionBudgetMs = null, int EffectiveProcessCollectionBudgetMs = 2000,
    int? IoLimitMiBPerMinute = null, int EffectiveIoLimitMiBPerMinute = 64);
public sealed record HostLogSourceAuditDetails(Guid SourceId, Guid Generation, bool Enabled, string Version);
public sealed record HostMetricThresholdAuditDetails(Guid ThresholdId, Guid AgentId, int Kind, string Source, string? Dimension, bool Enabled, int Comparison, double Value, int FreshnessSeconds, string Version);
public sealed record InventorySettingsAuditDetails(int? ScanIntervalSeconds, int EffectiveScanIntervalSeconds, string Revision, string Version,
    bool? CollectCommandLine = null, bool EffectiveCollectCommandLine = false);
public sealed record AgentVersionAuditDetails(Guid? PreviousPackageId, Guid? PackageId);
public sealed record AuditFeedEntry(DateTimeOffset OccurredAt, Guid? ActorId, Guid? SubjectId, AuditFeedAction Action, AuditFeedOutcome Outcome,
    AgentSettingsAuditDetails? AgentSettings = null, string? Reference = null, Guid? AgentId = null, AgentQueueCapacityAuditDetails? QueueCapacity = null,
    AgentMetricSettingsAuditDetails? MetricSettings = null, HostLogSourceAuditDetails? HostLogSource = null,
    InventorySettingsAuditDetails? InventorySettings = null, HostMetricThresholdAuditDetails? MetricThreshold = null,
    AgentVersionAuditDetails? AgentVersion = null);
public sealed record AuditFeedPage(AuditFeedSource Source, IReadOnlyList<AuditFeedEntry> Items, int Page, bool HasMore, bool LimitReached);
public sealed record AuditFeedRequest(AuditFeedSource Source, OperationAuditQuery Query);

public static class AuditFeedLimits
{
    public const int PageSize = 50;
    public static bool Valid(OperationAuditQuery query) => query.From.Offset == TimeSpan.Zero && query.To.Offset == TimeSpan.Zero &&
        query.To > query.From && query.To - query.From <= TimeSpan.FromDays(31) && query.Page is >= 1 and <= 1000;
}
