using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Operations;
using Vigiloom.HostMonitoring.Domain;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

/// <summary>Returns only allow-listed Agent audit fields from this module.</summary>
public sealed class HostAuditFeed(IDbContextFactory<HostMonitoringDbContext> contexts)
{
    public async Task<AuditFeedPage> QueryAsync(AuditFeedSource source, OperationAuditQuery query, CancellationToken token)
    {
        if (source is not (AuditFeedSource.AgentSettings or AuditFeedSource.AgentQueueCapacity or AuditFeedSource.AgentMetricSettings or AuditFeedSource.HostMetricThresholds or AuditFeedSource.HostLogSources))
            throw new ArgumentException("Unsupported host audit source.");
        await using HostMonitoringDbContext db = await contexts.CreateDbContextAsync(token);
        return await AgentAuditFeedCore.QueryAsync(db, source, query, token);
    }
}

internal static class AgentAuditFeedCore
{
    private sealed record ThresholdAuditRow(DateTimeOffset OccurredAt, Guid ActorId, Guid DeviceId, Guid ThresholdId,
        bool Enabled, HostMetricComparison Comparison, double Value, int FreshnessSeconds, byte[] Version,
        Guid AgentId, AgentMetricKind Kind, string Source, string? Dimension);

    public static async Task<AuditFeedPage> QueryAsync(DbContext db, AuditFeedSource source, OperationAuditQuery query, CancellationToken token)
    {
        if (!AuditFeedLimits.Valid(query) || source is not (AuditFeedSource.AgentSettings or AuditFeedSource.AgentQueueCapacity or AuditFeedSource.AgentMetricSettings or AuditFeedSource.HostLogSources or AuditFeedSource.HostMetricThresholds))
            throw new ArgumentException("Invalid audit source or range.");
        int skip = (query.Page - 1) * AuditFeedLimits.PageSize;
        AuditFeedEntry[] entries;
        bool more;
        if (source == AuditFeedSource.HostMetricThresholds)
        {
            ThresholdAuditRow[] rows = await (from audit in db.Set<HostMetricThresholdAudit>().AsNoTracking()
                join threshold in db.Set<HostMetricThreshold>().AsNoTracking() on audit.ThresholdId equals threshold.Id into thresholds
                from live in thresholds.DefaultIfEmpty()
                where audit.OccurredAt >= query.From && audit.OccurredAt < query.To
                orderby audit.OccurredAt descending, audit.RowId descending
                select new ThresholdAuditRow(audit.OccurredAt, audit.ActorId, audit.DeviceId, audit.ThresholdId, audit.Enabled, audit.Comparison,
                    audit.Value, audit.FreshnessSeconds, audit.Version, audit.AgentId ?? (Guid?)live.AgentId ?? Guid.Empty,
                    audit.Kind ?? (AgentMetricKind?)live.Kind ?? default, audit.Source ?? live.Source ?? "",
                    audit.AgentId.HasValue ? audit.Dimension : live.Dimension))
                .Skip(skip).Take(AuditFeedLimits.PageSize + 1).ToArrayAsync(token);
            more = rows.Length > AuditFeedLimits.PageSize;
            entries = rows.Take(AuditFeedLimits.PageSize).Select(row =>
            {
                bool valid = row.ThresholdId != Guid.Empty && row.AgentId != Guid.Empty && Enum.IsDefined(row.Kind) &&
                    row.Kind != AgentMetricKind.CollectionUnavailable && !string.IsNullOrWhiteSpace(row.Source) &&
                    Enum.IsDefined(row.Comparison) && double.IsFinite(row.Value) &&
                    row.Value is >= 0 and <= AgentMetricBatchCodec.MaximumValue && row.FreshnessSeconds is >= 30 and <= 86400 && row.Version.Length == 8;
                HostMetricThresholdAuditDetails? details = valid ? new HostMetricThresholdAuditDetails(row.ThresholdId, row.AgentId, (int)row.Kind, row.Source, row.Dimension,
                    row.Enabled, (int)row.Comparison, row.Value, row.FreshnessSeconds, Convert.ToBase64String(row.Version)) : null;
                return new AuditFeedEntry(row.OccurredAt, row.ActorId, row.DeviceId,
                    valid ? AuditFeedAction.HostMetricThresholdChanged : AuditFeedAction.Unknown, AuditFeedOutcome.Recorded, MetricThreshold: details);
            }).ToArray();
        }
        else if (source == AuditFeedSource.HostLogSources)
        {
            var rows = await db.Set<HostLogSourceAudit>().AsNoTracking().Where(x => x.OccurredAt >= query.From && x.OccurredAt < query.To)
                .OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.RowId).Skip(skip).Take(AuditFeedLimits.PageSize + 1)
                .Select(x => new { x.OccurredAt, x.ActorId, x.DeviceId, x.SourceId, x.Action, x.Generation, x.Enabled, x.Version }).ToArrayAsync(token);
            more = rows.Length > AuditFeedLimits.PageSize;
            entries = rows.Take(AuditFeedLimits.PageSize).Select(row =>
            {
                AuditFeedAction action = row.Action switch
                {
                    HostLogSourceAction.Created => AuditFeedAction.HostLogSourceCreated,
                    HostLogSourceAction.Updated => AuditFeedAction.HostLogSourceUpdated,
                    HostLogSourceAction.Retired => AuditFeedAction.HostLogSourceRetired,
                    _ => AuditFeedAction.Unknown
                };
                bool valid = action != AuditFeedAction.Unknown && row.SourceId != Guid.Empty && row.Generation != Guid.Empty && row.Version.Length == 8;
                HostLogSourceAuditDetails? details = valid ? new HostLogSourceAuditDetails(row.SourceId, row.Generation, row.Enabled, Convert.ToBase64String(row.Version)) : null;
                return new AuditFeedEntry(row.OccurredAt, row.ActorId, row.DeviceId, valid ? action : AuditFeedAction.Unknown, AuditFeedOutcome.Recorded, HostLogSource: details);
            }).ToArray();
        }
        else if (source == AuditFeedSource.AgentMetricSettings)
        {
            var rows = await db.Set<AgentMetricSettingAudit>().AsNoTracking().Where(x => x.OccurredAt >= query.From && x.OccurredAt < query.To)
                .OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.RowId).Skip(skip).Take(AuditFeedLimits.PageSize + 1)
                .Select(x => new { x.OccurredAt, x.ActorId, x.DeviceId, x.HostIntervalSeconds, x.ProcessIntervalSeconds, x.CpuMillisecondsPerMinute, x.WorkingSetLimitMiB, x.ProcessCollectionBudgetMs, x.IoLimitMiBPerMinute,
                    x.EffectiveHostIntervalSeconds, x.EffectiveProcessIntervalSeconds, x.EffectiveCpuMillisecondsPerMinute, x.EffectiveWorkingSetLimitMiB, x.EffectiveProcessCollectionBudgetMs, x.EffectiveIoLimitMiBPerMinute, x.EffectiveRevision, x.ChangeVersion }).ToArrayAsync(token);
            more = rows.Length > AuditFeedLimits.PageSize;
            entries = rows.Take(AuditFeedLimits.PageSize).Select(row =>
            {
                AgentMetricSettings effective = new(row.EffectiveHostIntervalSeconds, row.EffectiveProcessIntervalSeconds, row.EffectiveCpuMillisecondsPerMinute, row.EffectiveWorkingSetLimitMiB, row.EffectiveProcessCollectionBudgetMs, row.EffectiveIoLimitMiBPerMinute);
                bool valid = AgentMetricConfiguration.Valid(new(row.HostIntervalSeconds, row.ProcessIntervalSeconds, row.CpuMillisecondsPerMinute, row.WorkingSetLimitMiB, row.ProcessCollectionBudgetMs, row.IoLimitMiBPerMinute)) && effective.IsValid() &&
                    row.ChangeVersion.Length == 8 && (row.HostIntervalSeconds is null || row.HostIntervalSeconds == effective.HostIntervalSeconds) &&
                    (row.ProcessIntervalSeconds is null || row.ProcessIntervalSeconds == effective.ProcessIntervalSeconds) &&
                    (row.CpuMillisecondsPerMinute is null || row.CpuMillisecondsPerMinute == effective.CpuMillisecondsPerMinute) &&
                    (row.WorkingSetLimitMiB is null || row.WorkingSetLimitMiB == effective.WorkingSetLimitMiB) &&
                    (row.ProcessCollectionBudgetMs is null || row.ProcessCollectionBudgetMs == effective.ProcessCollectionBudgetMs) &&
                    (row.IoLimitMiBPerMinute is null || row.IoLimitMiBPerMinute == effective.IoLimitMiBPerMinute) &&
                    (row.DeviceId is not null ||
                        (row.HostIntervalSeconds ?? AgentMetricSettings.Default.HostIntervalSeconds) == effective.HostIntervalSeconds &&
                        (row.ProcessIntervalSeconds ?? AgentMetricSettings.Default.ProcessIntervalSeconds) == effective.ProcessIntervalSeconds &&
                        (row.CpuMillisecondsPerMinute ?? AgentMetricSettings.Default.CpuMillisecondsPerMinute) == effective.CpuMillisecondsPerMinute &&
                        (row.WorkingSetLimitMiB ?? AgentMetricSettings.Default.WorkingSetLimitMiB) == effective.WorkingSetLimitMiB &&
                        (row.ProcessCollectionBudgetMs ?? AgentMetricSettings.Default.ProcessCollectionBudgetMs) == effective.ProcessCollectionBudgetMs &&
                        (row.IoLimitMiBPerMinute ?? AgentMetricSettings.Default.IoLimitMiBPerMinute) == effective.IoLimitMiBPerMinute) &&
                    (new AgentMetricSettingsSnapshot(AgentMetricSettingsSnapshot.CurrentSchema, row.EffectiveRevision, effective).IsValid() ||
                        row.IoLimitMiBPerMinute is null && AgentMetricSettingsSnapshot.MatchesLegacyAuditRevision(effective, row.EffectiveRevision, row.CpuMillisecondsPerMinute is null, row.WorkingSetLimitMiB is null, row.ProcessCollectionBudgetMs is null));
                AgentMetricSettingsAuditDetails? details = valid ? new AgentMetricSettingsAuditDetails(row.HostIntervalSeconds, row.ProcessIntervalSeconds,
                    row.EffectiveHostIntervalSeconds, row.EffectiveProcessIntervalSeconds, row.EffectiveRevision, Convert.ToBase64String(row.ChangeVersion),
                    row.CpuMillisecondsPerMinute, row.EffectiveCpuMillisecondsPerMinute, row.WorkingSetLimitMiB, row.EffectiveWorkingSetLimitMiB,
                    row.ProcessCollectionBudgetMs, row.EffectiveProcessCollectionBudgetMs, row.IoLimitMiBPerMinute, row.EffectiveIoLimitMiBPerMinute) : null;
                return new AuditFeedEntry(row.OccurredAt, row.ActorId, row.DeviceId,
                    valid ? AuditFeedAction.AgentMetricSettingsChanged : AuditFeedAction.Unknown, AuditFeedOutcome.Recorded, MetricSettings: details);
            }).ToArray();
        }
        else if (source == AuditFeedSource.AgentQueueCapacity)
        {
            var rows = await db.Set<AgentQueueCapacityAudit>().AsNoTracking().Where(x => x.OccurredAt >= query.From && x.OccurredAt < query.To)
                .OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.RowId).Skip(skip).Take(AuditFeedLimits.PageSize + 1)
                .Select(x => new { x.OccurredAt, x.ActorId, x.DeviceId, x.PayloadBytes, x.BatchCount,
                    x.EffectivePayloadBytes, x.EffectiveBatchCount, x.EffectiveRevision, x.ChangeVersion }).ToArrayAsync(token);
            more = rows.Length > AuditFeedLimits.PageSize;
            entries = rows.Take(AuditFeedLimits.PageSize).Select(row =>
            {
                AgentQueueCapacity effective = new(row.EffectivePayloadBytes, row.EffectiveBatchCount);
                bool valid = AgentQueueCapacityConfiguration.Valid(new(row.PayloadBytes, row.BatchCount)) && effective.IsValid() &&
                    row.ChangeVersion.Length == 8 && (row.PayloadBytes is null || row.PayloadBytes == effective.PayloadBytes) &&
                    (row.BatchCount is null || row.BatchCount == effective.BatchCount) &&
                    new AgentQueueCapacitySnapshot(AgentQueueCapacitySnapshot.CurrentSchema, row.EffectiveRevision, effective).IsValid();
                AgentQueueCapacityAuditDetails? details = valid ? new AgentQueueCapacityAuditDetails(row.PayloadBytes, row.BatchCount, row.EffectivePayloadBytes,
                    row.EffectiveBatchCount, row.EffectiveRevision, Convert.ToBase64String(row.ChangeVersion)) : null;
                return new AuditFeedEntry(row.OccurredAt, row.ActorId, row.DeviceId,
                    valid ? AuditFeedAction.AgentQueueCapacityChanged : AuditFeedAction.Unknown, AuditFeedOutcome.Recorded, QueueCapacity: details);
            }).ToArray();
        }
        else
        {
            AgentSettingAudit[] rows = await db.Set<AgentSettingAudit>().AsNoTracking().Where(x => x.OccurredAt >= query.From && x.OccurredAt < query.To)
                .OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.RowId).Skip(skip).Take(AuditFeedLimits.PageSize + 1)
                .ToArrayAsync(token);
            more = rows.Length > AuditFeedLimits.PageSize;
            entries = rows.Take(AuditFeedLimits.PageSize).Select(row =>
            {
                AgentSettings effective = new(row.EffectiveHeartbeatSeconds, row.EffectiveSettingsPollSeconds, row.EffectiveBatchIntervalSeconds)
                    { Features = (AgentFeatures?)row.EffectiveFeatures };
                AgentSettingsOverrides overrides = new(row.HeartbeatSeconds, row.SettingsPollSeconds, row.BatchIntervalSeconds)
                    { Features = new((AgentFeatures)row.EnabledFeatures, (AgentFeatures)row.DisabledFeatures) };
                bool valid = AgentConfiguration.Valid(overrides) && effective.IsValid() && row.ChangeVersion.Length == 8 &&
                    (row.HeartbeatSeconds is null || row.HeartbeatSeconds == effective.HeartbeatSeconds) &&
                    (row.SettingsPollSeconds is null || row.SettingsPollSeconds == effective.SettingsPollSeconds) &&
                    (row.BatchIntervalSeconds is null || row.BatchIntervalSeconds == effective.BatchIntervalSeconds) &&
                    new AgentSettingsSnapshot(AgentSettingsSnapshot.CurrentSchema, row.EffectiveRevision, effective).IsValid();
                AgentSettingsAuditDetails? details = valid ? new AgentSettingsAuditDetails(row.HeartbeatSeconds, row.SettingsPollSeconds, row.BatchIntervalSeconds,
                    row.EffectiveHeartbeatSeconds, row.EffectiveSettingsPollSeconds, row.EffectiveBatchIntervalSeconds,
                    row.EffectiveRevision, Convert.ToBase64String(row.ChangeVersion))
                    { Features = overrides.Features, EffectiveFeatures = effective.Features } : null;
                return new AuditFeedEntry(row.OccurredAt, row.ActorId, row.DeviceId,
                    valid ? AuditFeedAction.AgentSettingsChanged : AuditFeedAction.Unknown, AuditFeedOutcome.Recorded, details);
            }).ToArray();
        }
        return new(source, entries, query.Page, more && query.Page < 1000, more && query.Page == 1000);
    }
}
