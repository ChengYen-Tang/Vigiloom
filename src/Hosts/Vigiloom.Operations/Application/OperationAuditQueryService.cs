using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application;

/// <summary>Reads only bounded, approved audit fields for Administrator diagnosis.</summary>
public sealed class OperationAuditQueryService(IDbContextFactory<OperationsDbContext> contexts)
{
    public const int PageSize = 50;
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true
    };

    public static bool Valid(OperationAuditQuery query) => OperationAuditQueryValidation.Valid(query);

    public async Task<OperationAuditPage> QueryAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, 0, cancellationToken);

    public async Task<OperationAuditPage> QueryPingAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.PingSettingsChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryAuditRetentionAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.AuditRetentionChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryHostMetricRetentionAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.HostMetricRetentionChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryTelemetryRetentionAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.TelemetryRetentionChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryAgentReplayAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.AgentReplayPolicyChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryAgentInboxAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.AgentInboxSettingsChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryAgentPackagesAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.AgentPackageSourceChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryAgentRegistrationAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.AgentRegistrationRecordedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryServiceApprovalsAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.ServiceApprovedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryServiceSourcesAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.ServiceSourceChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryGroupsAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.GroupChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryPublicationsAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.PublicationChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryInstancePoliciesAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.InstancePolicyChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryServiceInstancesAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.ServiceInstanceChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryServiceCollectionsAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.ServiceCollectionChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryLogQuotaAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.LogQuotaChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryTraceQuotaAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.TraceQuotaChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryCollectorsAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.CollectorChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryHealthTargetsAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.HealthTargetChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryHealthNetworkPoliciesAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.HealthNetworkPolicyChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryIntelligenceAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.IntelligenceRevisionActivatedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryLineAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.LineSettingsChangedV1, cancellationToken);

    public async Task<OperationAuditPage> QueryEventTimelineAsync(OperationAuditQuery query, CancellationToken cancellationToken)
        => await QueryAsync(query, AuditKinds.EventTimelineAccessedV1, cancellationToken);

    private async Task<OperationAuditPage> QueryAsync(OperationAuditQuery query, short kind, CancellationToken cancellationToken)
    {
        if (!Valid(query)) throw new ArgumentException("Use a UTC range of at most 31 days and a valid page.", nameof(query));
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(cancellationToken);
        var rows = await db.AuditEvents.AsNoTracking().Where(x => x.OccurredAt >= query.From && x.OccurredAt < query.To &&
                (kind != 0 ? x.Kind == kind || (kind == AuditKinds.AgentRegistrationRecordedV1 && x.Kind == AuditKinds.AgentVersionAssignedV1) || (kind == AuditKinds.EventTimelineAccessedV1 && x.Kind == AuditKinds.EventEvidenceAccessedV1) || (kind == AuditKinds.PublicationChangedV1 && x.Kind == AuditKinds.PublicationTemplateChangedV1) || (kind == AuditKinds.AgentInboxSettingsChangedV1 && x.Kind == AuditKinds.AgentInboxCleanupActivatedV1) ||
                    (kind == AuditKinds.AgentPackageSourceChangedV1 && (x.Kind == AuditKinds.AgentPackageCatalogueRefreshedV1 || x.Kind == AuditKinds.AgentPackageTrustInitializedV1)) ||
                    (kind == AuditKinds.IntelligenceRevisionActivatedV1 && (x.Kind == AuditKinds.IntelligencePolicyChangedV1 || x.Kind == AuditKinds.AdvisoryImportAbandonedV1 || x.Kind == AuditKinds.AdvisoryCredentialChangedV1 || x.Kind == AuditKinds.IntelligenceRevisionRevokedV1 || x.Kind == AuditKinds.IntelligenceOfflineImportedV1 || x.Kind == AuditKinds.SigmaRuleStateChangedV1 || x.Kind == AuditKinds.BaselineExceptionRecordedV1)) :
                    x.Kind != AuditKinds.AgentRegistrationRecordedV1 && x.Kind != AuditKinds.AgentVersionAssignedV1 && x.Kind != AuditKinds.AuditRetentionChangedV1 && x.Kind != AuditKinds.HostMetricRetentionChangedV1 && x.Kind != AuditKinds.TelemetryRetentionChangedV1 && x.Kind != AuditKinds.PingSettingsChangedV1 && x.Kind != AuditKinds.AgentReplayPolicyChangedV1 && x.Kind != AuditKinds.AgentInboxSettingsChangedV1 && x.Kind != AuditKinds.AgentInboxCleanupActivatedV1 && x.Kind != AuditKinds.AgentPackageSourceChangedV1 && x.Kind != AuditKinds.AgentPackageCatalogueRefreshedV1 && x.Kind != AuditKinds.AgentPackageTrustInitializedV1 && x.Kind != AuditKinds.ServiceApprovedV1 && x.Kind != AuditKinds.ServiceSourceChangedV1 && x.Kind != AuditKinds.GroupChangedV1 && x.Kind != AuditKinds.PublicationChangedV1 && x.Kind != AuditKinds.PublicationTemplateChangedV1 && x.Kind != AuditKinds.InstancePolicyChangedV1 && x.Kind != AuditKinds.ServiceInstanceChangedV1 && x.Kind != AuditKinds.ServiceCollectionChangedV1 && x.Kind != AuditKinds.LogQuotaChangedV1 && x.Kind != AuditKinds.TraceQuotaChangedV1 && x.Kind != AuditKinds.CollectorChangedV1 && x.Kind != AuditKinds.HealthTargetChangedV1 && x.Kind != AuditKinds.HealthNetworkPolicyChangedV1 && x.Kind != AuditKinds.IntelligenceRevisionActivatedV1 && x.Kind != AuditKinds.IntelligencePolicyChangedV1 && x.Kind != AuditKinds.AdvisoryImportAbandonedV1 && x.Kind != AuditKinds.AdvisoryCredentialChangedV1 && x.Kind != AuditKinds.IntelligenceRevisionRevokedV1 && x.Kind != AuditKinds.IntelligenceOfflineImportedV1 && x.Kind != AuditKinds.SigmaRuleStateChangedV1 && x.Kind != AuditKinds.BaselineExceptionRecordedV1 && x.Kind != AuditKinds.LineSettingsChangedV1 && x.Kind != AuditKinds.EventTimelineAccessedV1 && x.Kind != AuditKinds.EventEvidenceAccessedV1))
            .OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.RowId)
            .Skip((query.Page - 1) * PageSize).Take(PageSize + 1)
            .Select(x => new { x.OccurredAt, x.ActorId, x.ResourceId, x.Kind, x.Details }).ToArrayAsync(cancellationToken);
        OperationAuditEntry[] entries = rows.Take(PageSize).Select(x => new OperationAuditEntry(x.OccurredAt, x.ActorId, x.ResourceId,
            x.Kind == AuditKinds.SpeedSettingsChangedV1 ? ReadSpeedSettings(x.Details) : null,
            x.Kind == AuditKinds.PingSettingsChangedV1 ? ReadPingSettings(x.Details) : null,
            x.Kind == AuditKinds.AgentReplayPolicyChangedV1 ? ReadAgentReplayPolicy(x.Details) : null,
            x.Kind == AuditKinds.ServiceApprovedV1 ? ReadServiceApproval(x.Details) : null,
            x.Kind == AuditKinds.ServiceSourceChangedV1 ? ReadServiceSource(x.Details) : null,
            x.Kind == AuditKinds.GroupChangedV1 ? ReadGroup(x.Details) : null,
            x.Kind == AuditKinds.InstancePolicyChangedV1 ? ReadInstancePolicy(x.Details) : null,
            x.Kind == AuditKinds.ServiceInstanceChangedV1 ? ReadServiceInstance(x.Details) : null,
            x.Kind == AuditKinds.ServiceCollectionChangedV1 ? ReadServiceCollection(x.Details) : null,
            x.Kind == AuditKinds.LogQuotaChangedV1 ? ReadLogQuota(x.Details) : null,
            x.Kind == AuditKinds.TraceQuotaChangedV1 ? ReadTraceQuota(x.Details) : null,
            x.Kind == AuditKinds.CollectorChangedV1 ? ReadCollector(x.Details) : null,
            x.Kind == AuditKinds.HealthTargetChangedV1 ? ReadHealthTarget(x.Details) : null,
            x.Kind == AuditKinds.HealthNetworkPolicyChangedV1 ? ReadHealthNetworkPolicy(x.Details) : null,
            x.Kind == AuditKinds.SpeedRetentionChangedV1 ? ReadSpeedRetention(x.Details) : null,
            x.Kind == AuditKinds.AgentInboxSettingsChangedV1 ? ReadAgentInboxSettings(x.Details) : null,
            x.Kind == AuditKinds.AgentInboxCleanupActivatedV1 ? ReadAgentInboxActivation(x.Details) : null,
            x.Kind == AuditKinds.AgentPackageSourceChangedV1 ? ReadAgentPackageSource(x.Details) : null,
            x.Kind == AuditKinds.AgentPackageCatalogueRefreshedV1 ? ReadAgentPackageCatalogue(x.Details) : null,
            x.Kind == AuditKinds.AgentPackageTrustInitializedV1 ? ReadAgentPackageTrust(x.Details) : null,
            x.Kind == AuditKinds.PublicationChangedV1 ? ReadPublication(x.Details) : null,
            x.Kind == AuditKinds.PublicationTemplateChangedV1 ? ReadPublicationTemplate(x.Details) : null,
            x.Kind == AuditKinds.DeploymentLinkChangedV1 ? ReadDeploymentLink(x.Details) : null,
            x.Kind == AuditKinds.IntelligenceRevisionActivatedV1 ? ReadIntelligenceRevision(x.Details) : null,
            x.Kind == AuditKinds.IntelligencePolicyChangedV1 ? ReadIntelligencePolicy(x.Details) : null,
            x.Kind == AuditKinds.AdvisoryImportAbandonedV1 ? ReadAdvisoryImport(x.Details) : null,
            x.Kind == AuditKinds.AdvisoryCredentialChangedV1 ? ReadAdvisoryCredential(x.Details) : null,
            x.Kind == AuditKinds.IntelligenceRevisionRevokedV1 ? ReadIntelligenceRevocation(x.Details) : null,
            x.Kind == AuditKinds.IntelligenceOfflineImportedV1 ? ReadIntelligenceOfflineImport(x.Details) : null,
            x.Kind == AuditKinds.SigmaRuleStateChangedV1 ? ReadSigmaRuleState(x.Details) : null,
            x.Kind == AuditKinds.BaselineExceptionRecordedV1 ? ReadBaselineException(x.Details) : null,
            x.Kind == AuditKinds.LineSettingsChangedV1 ? ReadLineSettings(x.Details) : null,
            x.Kind == AuditKinds.AuditRetentionChangedV1 ? ReadAuditRetention(x.Details) : null,
            x.Kind == AuditKinds.HostMetricRetentionChangedV1 ? ReadHostMetricRetention(x.Details) : null,
            x.Kind == AuditKinds.TelemetryRetentionChangedV1 ? ReadTelemetryRetention(x.Details) : null,
            x.Kind == AuditKinds.EventTimelineAccessedV1 ? ReadEventTimeline(x.Details) : null,
            x.Kind == AuditKinds.EventEvidenceAccessedV1 ? ReadEventEvidence(x.Details) : null,
            x.Kind == AuditKinds.AgentRegistrationRecordedV1 ? ReadAgentRegistration(x.Details) : null,
            x.Kind == AuditKinds.AgentVersionAssignedV1 ? ReadAgentAssignment(x.Details) : null)).ToArray();
        bool more = rows.Length > PageSize;
        return new(entries, query.Page, more && query.Page < 1000, more && query.Page == 1000);
    }

    private static AgentRegistrationRecorded? ReadAgentRegistration(string details)
    {
        try { AgentRegistrationRecorded? value = JsonSerializer.Deserialize<AgentRegistrationRecorded>(details, Options); return value is not null && OperationAuditValidation.IsValid(value) ? value : null; }
        catch (JsonException) { return null; }
    }

    private static AgentVersionAssigned? ReadAgentAssignment(string details)
    {
        try { AgentVersionAssigned? value = JsonSerializer.Deserialize<AgentVersionAssigned>(details, Options); return value is not null && OperationAuditValidation.IsValid(value) ? value : null; }
        catch (JsonException) { return null; }
    }

    private static EventEvidenceAccessed? ReadEventEvidence(string details)
    {
        try
        {
            EventEvidenceAccessed? value = JsonSerializer.Deserialize<EventEvidenceAccessed>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static EventTimelineAccessed? ReadEventTimeline(string details)
    {
        try
        {
            EventTimelineAccessed? value = JsonSerializer.Deserialize<EventTimelineAccessed>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static AuditRetentionChanged? ReadAuditRetention(string details)
    {
        try
        {
            AuditRetentionChanged? value = JsonSerializer.Deserialize<AuditRetentionChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static HostMetricRetentionChanged? ReadHostMetricRetention(string details)
    {
        try
        {
            HostMetricRetentionChanged? value = JsonSerializer.Deserialize<HostMetricRetentionChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static TelemetryRetentionChanged? ReadTelemetryRetention(string details)
    {
        try
        {
            TelemetryRetentionChanged? value = JsonSerializer.Deserialize<TelemetryRetentionChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static LineSettingsChanged? ReadLineSettings(string details)
    {
        try
        {
            LineSettingsChanged? value = JsonSerializer.Deserialize<LineSettingsChanged>(details, Options);
            return value?.Action is LineAuditAction.Channel or LineAuditAction.Group ? value : null;
        }
        catch (JsonException) { return null; }
    }

    internal static BaselineExceptionRecorded? ReadBaselineException(string details)
    {
        try
        {
            BaselineExceptionRecorded? value = JsonSerializer.Deserialize<BaselineExceptionRecorded>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static SigmaRuleStateChanged? ReadSigmaRuleState(string details)
    {
        try
        {
            SigmaRuleStateChanged? value = JsonSerializer.Deserialize<SigmaRuleStateChanged>(details, Options);
            return value?.TestId.Version == 7 ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static IntelligenceOfflineImported? ReadIntelligenceOfflineImport(string details)
    {
        try
        {
            IntelligenceOfflineImported? value = JsonSerializer.Deserialize<IntelligenceOfflineImported>(details, Options);
            return value?.RevisionId.Version == 7 ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static IntelligenceRevisionRevoked? ReadIntelligenceRevocation(string details)
    {
        try
        {
            IntelligenceRevisionRevoked? value = JsonSerializer.Deserialize<IntelligenceRevisionRevoked>(details, Options);
            return value?.RevisionId.Version == 7 ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static AdvisoryCredentialChanged? ReadAdvisoryCredential(string details)
    {
        try { return JsonSerializer.Deserialize<AdvisoryCredentialChanged>(details, Options); }
        catch (JsonException) { return null; }
    }

    private static AdvisoryImportAbandoned? ReadAdvisoryImport(string details)
    {
        try
        {
            AdvisoryImportAbandoned? value = JsonSerializer.Deserialize<AdvisoryImportAbandoned>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static IntelligenceRevisionActivated? ReadIntelligenceRevision(string details)
    {
        try
        {
            IntelligenceRevisionActivated? value = JsonSerializer.Deserialize<IntelligenceRevisionActivated>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static IntelligencePolicyChanged? ReadIntelligencePolicy(string details)
    {
        try
        {
            IntelligencePolicyChanged? value = JsonSerializer.Deserialize<IntelligencePolicyChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static SpeedSettingsChanged? ReadSpeedSettings(string details)
    {
        try
        {
            SpeedSettingsChanged? value = JsonSerializer.Deserialize<SpeedSettingsChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static SpeedRetentionChanged? ReadSpeedRetention(string details)
    {
        try
        {
            SpeedRetentionChanged? value = JsonSerializer.Deserialize<SpeedRetentionChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static AgentInboxSettingsChanged? ReadAgentInboxSettings(string details)
    {
        try
        {
            AgentInboxSettingsChanged? value = JsonSerializer.Deserialize<AgentInboxSettingsChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static AgentPackageSourceChanged? ReadAgentPackageSource(string details)
    {
        try
        {
            AgentPackageSourceChanged? value = JsonSerializer.Deserialize<AgentPackageSourceChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static AgentPackageCatalogueRefreshed? ReadAgentPackageCatalogue(string details)
    {
        try
        {
            AgentPackageCatalogueRefreshed? value = JsonSerializer.Deserialize<AgentPackageCatalogueRefreshed>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static AgentPackageTrustInitialized? ReadAgentPackageTrust(string details)
    {
        try
        {
            AgentPackageTrustInitialized? value = JsonSerializer.Deserialize<AgentPackageTrustInitialized>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static AgentInboxCleanupActivated? ReadAgentInboxActivation(string details)
    {
        try
        {
            AgentInboxCleanupActivated? value = JsonSerializer.Deserialize<AgentInboxCleanupActivated>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static CollectorChanged? ReadCollector(string details)
    {
        try
        {
            CollectorChanged? value = JsonSerializer.Deserialize<CollectorChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static HealthTargetChanged? ReadHealthTarget(string details)
    {
        try
        {
            HealthTargetChanged? value = JsonSerializer.Deserialize<HealthTargetChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static HealthNetworkPolicyChanged? ReadHealthNetworkPolicy(string details)
    {
        try
        {
            HealthNetworkPolicyChanged? value = JsonSerializer.Deserialize<HealthNetworkPolicyChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static PingSettingsChanged? ReadPingSettings(string details)
    {
        try
        {
            PingSettingsChanged? value = JsonSerializer.Deserialize<PingSettingsChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static AgentReplayPolicyChanged? ReadAgentReplayPolicy(string details)
    {
        try
        {
            AgentReplayPolicyChanged? value = JsonSerializer.Deserialize<AgentReplayPolicyChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static ServiceApproved? ReadServiceApproval(string details)
    {
        try
        {
            ServiceApproved? value = JsonSerializer.Deserialize<ServiceApproved>(details, Options);
            return value?.SourceId is null or { Version: 7 } ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static ServiceSourceChanged? ReadServiceSource(string details)
    {
        try
        {
            ServiceSourceChanged? value = JsonSerializer.Deserialize<ServiceSourceChanged>(details, Options);
            return value?.Action is ServiceSourceAction.Issued or ServiceSourceAction.Revoked or ServiceSourceAction.CredentialRotated ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static PublicationChanged? ReadPublication(string details)
    {
        try
        {
            PublicationChanged? value = JsonSerializer.Deserialize<PublicationChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static PublicationTemplateChanged? ReadPublicationTemplate(string details)
    {
        try
        {
            PublicationTemplateChanged? value = JsonSerializer.Deserialize<PublicationTemplateChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static GroupChanged? ReadGroup(string details)
    {
        try
        {
            GroupChanged? value = JsonSerializer.Deserialize<GroupChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static InstancePolicyChanged? ReadInstancePolicy(string details)
    {
        try
        {
            InstancePolicyChanged? value = JsonSerializer.Deserialize<InstancePolicyChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static ServiceInstanceChanged? ReadServiceInstance(string details)
    {
        try
        {
            ServiceInstanceChanged? value = JsonSerializer.Deserialize<ServiceInstanceChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static DeploymentLinkChanged? ReadDeploymentLink(string details)
    {
        try
        {
            DeploymentLinkChanged? value = JsonSerializer.Deserialize<DeploymentLinkChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static ServiceCollectionChanged? ReadServiceCollection(string details)
    {
        try
        {
            ServiceCollectionChanged? value = JsonSerializer.Deserialize<ServiceCollectionChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static LogQuotaChanged? ReadLogQuota(string details)
    {
        try
        {
            LogQuotaChanged? value = JsonSerializer.Deserialize<LogQuotaChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    private static TraceQuotaChanged? ReadTraceQuota(string details)
    {
        try
        {
            TraceQuotaChanged? value = JsonSerializer.Deserialize<TraceQuotaChanged>(details, Options);
            return value is not null && OperationAuditValidation.IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }
}
