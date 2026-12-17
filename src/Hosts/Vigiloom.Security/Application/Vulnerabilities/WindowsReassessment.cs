using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Resources;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Application.Detection;

namespace Vigiloom.Security.Application.Vulnerabilities;

/// <summary>Reassesses supported Windows hosts when inventory or selected MSRC evidence changes.</summary>
public sealed class WindowsReassessment(IDbContextFactory<SecurityAnalysisDbContext> contexts, IAgentOwnerResolver resolver,
    IAgentOwnerVerifier owners, TimeProvider clock, ILogger<WindowsReassessment> logger, MicrosoftCatalogCache? catalog = null,
    INotificationWriter? notifications = null, IDeviceContextSource? devices = null, IDetectionTimelineWriter? timeline = null)
{
    private const int PageSize = 100;
    private static readonly TimeSpan MaximumAge = TimeSpan.FromDays(14);

    public async Task RunAsync(CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        Domain.Intelligence.IntelligenceSource? source = await db.IntelligenceSources.AsNoTracking().SingleOrDefaultAsync(x => x.Key == MsrcSnapshotStage.SourceKey && x.Enabled, token);
        if (source is null) return;
        Domain.Intelligence.IntelligenceActivation? active = await db.IntelligenceActivations.AsNoTracking().SingleOrDefaultAsync(x => x.SourceId == source.Id, token);
        DateTimeOffset now = clock.GetUtcNow();
        if (active is null || source.LastObservedRevisionId != active.RevisionId || source.LastSuccessfulCheckAt is not { } checkedAt ||
            checkedAt > now || checkedAt < now.AddSeconds(-source.StaleAfterSeconds) ||
            !await MsrcRevisionEligibility.IsPublishableAsync(db, source.Id, active.RevisionId, token)) return;
        long start = catalog?.NextHostCursor ?? 0;
        long cursor = start;
        bool wrapped = start == 0;
        CatalogRunBudget budget = new();
        bool rotationSaved = false;
        while (true)
        {
            var hosts = await db.InventorySources.AsNoTracking().Where(x => x.Source == InventorySource.HostSystem && x.RowId > cursor &&
                    (!wrapped || start == 0 || x.RowId <= start) &&
                    x.CurrentGeneration != null && x.LastStatus == InventorySnapshotStatus.Complete && x.LastOutcome == InventoryOutcome.Complete)
                .OrderBy(x => x.RowId).Take(PageSize).Select(x => new { x.RowId, x.DeviceId, x.AgentId, x.DeviceGeneration }).ToArrayAsync(token);
            if (hosts.Length == 0)
            {
                if (!wrapped) { cursor = 0; wrapped = true; continue; }
                return;
            }
            foreach (var item in hosts)
            {
                token.ThrowIfCancellationRequested();
                cursor = item.RowId;
                try
                {
                    InventoryOwner? owner = await resolver.ResolveAsync(item.DeviceId, token);
                    if (owner is null || owner.AgentId != item.AgentId || owner.DeviceGeneration != item.DeviceGeneration) continue;
                    now = clock.GetUtcNow();
                    WindowsHostEvidence? host = await WindowsHostInventory.LoadAsync(db, owner, now, MaximumAge, token);
                    if (host is null || MsrcWindowsProduct.ProductName(host.Host) is null) continue;
                    Domain.Vulnerabilities.VulnerabilityCoverage? coverage = await db.VulnerabilityCoverage.AsNoTracking().SingleOrDefaultAsync(x => x.DeviceId == owner.DeviceId && x.SourceId == source.Id, token);
                    if (coverage is not null && coverage.AgentId == owner.AgentId && coverage.DeviceGeneration == owner.DeviceGeneration &&
                        coverage.RevisionId == active.RevisionId && coverage.MatcherVersion == WindowsAssessmentWriter.MatcherVersion && coverage.HostSnapshotId == host.SnapshotId)
                    {
                        Dictionary<InventorySource, Domain.Vulnerabilities.VulnerabilityInventoryEvidence> inputs = await db.VulnerabilityInventoryEvidence.AsNoTracking().Where(x => x.RunId == coverage.RunId).ToDictionaryAsync(x => x.Source, token);
                        Guid? quickFix = await CurrentSnapshotIdAsync(owner, InventorySource.WindowsQuickFix, now, token);
                        Guid? updates = await CurrentSnapshotIdAsync(owner, InventorySource.WindowsUpdate, now, token);
                        var lastRun = await db.VulnerabilityRuns.AsNoTracking().Where(x => x.RunId == coverage.RunId)
                            .Select(x => new { x.CatalogComplete, x.CatalogCheckedAt, x.CompletedAt }).SingleOrDefaultAsync(token);
                        bool catalogFresh = catalog is null || lastRun is not null &&
                            CanReuseCatalog(lastRun.CatalogComplete, lastRun.CatalogCheckedAt, lastRun.CompletedAt, now);
                        if (catalogFresh && inputs.TryGetValue(InventorySource.WindowsQuickFix, out Domain.Vulnerabilities.VulnerabilityInventoryEvidence? previousQuick) && inputs.TryGetValue(InventorySource.WindowsUpdate, out Domain.Vulnerabilities.VulnerabilityInventoryEvidence? previousUpdate) &&
                            previousQuick.SnapshotId == quickFix && previousUpdate.SnapshotId == updates) continue;
                    }
                    WindowsProductAssessment assessment = await new WindowsProductEvaluation(contexts, clock, catalog, budget).EvaluateAsync(owner, MaximumAge, token);
                    if (!rotationSaved && catalog is not null && budget.Exhausted) { catalog.NextHostCursor = item.RowId; rotationSaved = true; }
                    if (assessment.Status == WindowsEvaluationStatus.Ready)
                        await new WindowsAssessmentWriter(contexts, owners, clock, notifications, devices, timeline).WriteAsync(owner, assessment, MaximumAge, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is InvalidDataException or DbException or DbUpdateException)
                {
                    logger.LogWarning(error, "Windows vulnerability reassessment failed for device {DeviceId}.", item.DeviceId);
                }
            }
            if (hosts.Length < PageSize)
            {
                if (!wrapped) { cursor = 0; wrapped = true; continue; }
                return;
            }
        }
    }

    // Retry incomplete lookups from the last attempt, not the oldest successful cache hit.
    internal static bool CanReuseCatalog(bool? complete, DateTimeOffset? checkedAt, DateTimeOffset completedAt, DateTimeOffset now) =>
        complete == true
            ? checkedAt is { } observed && observed <= now && observed >= now.AddHours(-23)
            : completedAt <= now && completedAt > now.AddMinutes(-15);

    private async Task<Guid?> CurrentSnapshotIdAsync(InventoryOwner owner, InventorySource source, DateTimeOffset now, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        return await (from state in db.InventorySources.AsNoTracking()
            join snapshot in db.InventorySnapshots.AsNoTracking() on new { state.AgentId, state.Source, Generation = state.LastAttemptGeneration }
                equals new { snapshot.AgentId, snapshot.Source, Generation = (long?)snapshot.Generation }
            where state.AgentId == owner.AgentId && state.DeviceId == owner.DeviceId && state.DeviceGeneration == owner.DeviceGeneration &&
                state.Source == source && snapshot.DeviceId == owner.DeviceId && snapshot.DeviceGeneration == owner.DeviceGeneration &&
                (state.LastStatus == InventorySnapshotStatus.Complete || state.LastStatus == InventorySnapshotStatus.Partial) &&
                (state.LastOutcome == InventoryOutcome.Complete || state.LastOutcome == InventoryOutcome.Partial) &&
                snapshot.Status == state.LastStatus && snapshot.Outcome == state.LastOutcome &&
                snapshot.ObservedAt <= now.AddMinutes(5) && snapshot.ObservedAt >= now.Subtract(MaximumAge)
            select (Guid?)snapshot.SnapshotId).SingleOrDefaultAsync(token);
    }
}
