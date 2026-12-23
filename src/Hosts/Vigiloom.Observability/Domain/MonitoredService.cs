using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Observability.Domain;

/// <summary>A centrally approved application service, independent of host devices.</summary>
public sealed class MonitoredService
{
    // A publication transaction has committed only after its caller returns from CommitAsync.
    // Until a post-commit fence is persisted, public history must remain unavailable.
    public static readonly DateTimeOffset PendingPublicSince = DateTimeOffset.MaxValue;
    private MonitoredService() { }

    public MonitoredService(ServiceCandidate candidate, DateTimeOffset approvedAt)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        Id = Guid.CreateVersion7();
        MetricSeriesScope = Id;
        CandidateId = candidate.Id;
        IsSelf = candidate.IsSelf;
        ServiceKey = candidate.ServiceKey;
        ServiceNamespace = candidate.ServiceNamespace;
        Environment = candidate.Environment;
        DisplayName = candidate.DisplayName;
        ApprovedAt = CreatedAt = UpdatedAt = approvedAt.ToUniversalTime();
    }

    /// <summary>Creates an observation record for an identity approved by the resource service.</summary>
    public static MonitoredService FromResource(Guid id, bool isSelf, string serviceKey, string environment, string displayName,
        DateTimeOffset approvedAt, string? serviceNamespace = null)
    {
        if (id.Version != 7) throw new ArgumentException("A version 7 service ID is required.", nameof(id));
        ServiceCandidate candidate = new(isSelf, serviceKey, environment, displayName, approvedAt, serviceNamespace);
        return new MonitoredService(candidate, approvedAt) { Id = id, MetricSeriesScope = id, CandidateId = null };
    }

    public Guid Id { get; private set; }
    public long RowId { get; private set; }
    // Preserves the hash prefix of existing metric series across upgrades.
    public Guid MetricSeriesScope { get; private set; }
    public Guid? ReportKeyId { get; private set; }
    public byte[]? ReportVerifier { get; private set; }

    internal void SetReportKey(Guid id, byte[] verifier, DateTimeOffset now)
    {
        if (IsSelf || RevokedAt is not null || ArchivedAt is not null)
            throw new InvalidOperationException("Reporting keys require an active external service.");
        ReportKeyId = id;
        ReportVerifier = verifier;
        UpdatedAt = now.ToUniversalTime();
    }

    public bool IsSelf { get; private set; }
    public Guid? CandidateId { get; private set; }
    public string ServiceKey { get; private set; } = "";
    public string ServiceNamespace { get; private set; } = "";
    public byte[] ServiceNamespaceBytes { get; private set; } = [];
    public string Environment { get; private set; } = "";
    public string DisplayName { get; private set; } = "";
    public DateTimeOffset ApprovedAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public DateTimeOffset? ArchivedAt { get; private set; }
    // Old metric windows cannot be re-created after their retained history is removed.
    public DateTimeOffset? MetricRetainedAfter { get; set; }
    public bool IsPublic { get; private set; }
    public DateTimeOffset? PublicSince { get; private set; }
    public string? PublicPolicyVersion { get; private set; }
    public byte[] Version { get; private set; } = [];
    public void Revoke(DateTimeOffset now)
    {
        if (RevokedAt is not null) return;
        RevokedAt = UpdatedAt = now.ToUniversalTime();
    }

    public void Resume(DateTimeOffset now)
    {
        if (ArchivedAt is not null) throw new InvalidOperationException("An archived service cannot resume collection.");
        if (RevokedAt is null) return;
        RevokedAt = null;
        ApprovedAt = UpdatedAt = now.ToUniversalTime();
    }

    public void SetPublication(bool isPublic, string? policyVersion, DateTimeOffset now)
    {
        if (isPublic && ArchivedAt is not null) throw new InvalidOperationException("An archived service cannot be published.");
        if (isPublic && (policyVersion is not (PublicationPolicy.BaselineVersion or PublicationPolicy.ServiceHistoryVersion or PublicationPolicy.ServiceHistoryDetailsVersion) || !PublicationPolicy.TryValidateName(DisplayName, out _)))
            throw new ArgumentException("An approved publication policy and a valid application name are required.");
        if (isPublic && (!IsPublic || policyVersion != PublicPolicyVersion)) PublicSince = PendingPublicSince;
        if (!isPublic) PublicSince = null;
        IsPublic = isPublic;
        if (isPublic) PublicPolicyVersion = policyVersion;
        UpdatedAt = now.ToUniversalTime();
    }

    public void Archive(DateTimeOffset now)
    {
        if (ArchivedAt is not null) return;
        Revoke(now);
        SetPublication(false, null, now);
        ArchivedAt = UpdatedAt = now.ToUniversalTime();
    }

    public void Restore(DateTimeOffset now)
    {
        if (ArchivedAt is null) return;
        ArchivedAt = null;
        UpdatedAt = now.ToUniversalTime();
    }

    public void ConfirmPublicSince(DateTimeOffset committedAfter)
    {
        if (!IsPublic || PublicSince != PendingPublicSince || committedAfter.Offset != TimeSpan.Zero || committedAfter >= PendingPublicSince)
            throw new InvalidOperationException("The publication period is not pending.");
        PublicSince = committedAfter;
    }
}
