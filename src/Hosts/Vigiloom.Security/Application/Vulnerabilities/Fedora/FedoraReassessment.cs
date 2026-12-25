using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Resources;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities.Fedora;

/// <summary>Refresh each detected release once per scheduled pass, sharing its package index across all hosts.</summary>
public sealed class FedoraReassessment(IDbContextFactory<SecurityAnalysisDbContext> contexts, IAgentOwnerResolver resolver,
    IAgentOwnerVerifier owners, TimeProvider clock, ILogger<FedoraReassessment> logger, IHttpClientFactory clients,
    IntelligencePublication publication, INotificationWriter? notifications = null, IDeviceContextSource? devices = null,
    IDetectionTimelineWriter? timeline = null)
{
    private static readonly TimeSpan MaximumAge = TimeSpan.FromDays(14);
    private sealed record Candidate(long RowId, Guid DeviceId, Guid AgentId, long Generation, Guid HostId, Guid PackagesId);
    private sealed record Active(IntelligenceSource Source, IntelligenceActivation Activation)
    {
        internal ILookup<(string, string), (string Id, RpmVersion Fix)>? Index { get; set; }
    }

    public async Task RunAsync(CancellationToken token)
    {
        Dictionary<FedoraTarget, Active?> catalogs = [];
        long cursor = 0;
        while (true)
        {
            await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
            DateTimeOffset now = clock.GetUtcNow();
            DateTimeOffset oldest = now - MaximumAge;
            // Skip unchanged hosts in SQL until their repository is due, even in large fleets.
            IQueryable<Domain.Vulnerabilities.VulnerabilityCoverage> unchanged =
                from previous in db.VulnerabilityCoverage.AsNoTracking()
                join source in db.IntelligenceSources.AsNoTracking() on previous.SourceId equals source.Id
                join activation in db.IntelligenceActivations.AsNoTracking() on source.Id equals activation.SourceId
                where previous.MatcherVersion == FedoraRevision.Matcher && previous.RevisionId == activation.RevisionId &&
                    source.LastObservedRevisionId == activation.RevisionId && source.LastError == null &&
                    source.LastCheckedAt != null && source.LastCheckedAt.Value.AddSeconds(source.UpdateIntervalSeconds) > now
                select previous;
            IQueryable<InventorySnapshot> snapshots =
                from s in db.InventorySources.AsNoTracking()
                join i in db.InventorySnapshots.AsNoTracking()
                    on new { s.AgentId, s.DeviceId, s.DeviceGeneration, s.Source, Generation = s.CurrentGeneration }
                    equals new { i.AgentId, i.DeviceId, i.DeviceGeneration, i.Source, Generation = (long?)i.Generation }
                where s.LastStatus == InventorySnapshotStatus.Complete && s.LastOutcome == InventoryOutcome.Complete &&
                    i.Status == InventorySnapshotStatus.Complete && i.Outcome == InventoryOutcome.Complete &&
                    i.ObservedAt >= oldest && i.ObservedAt <= now.AddMinutes(5)
                select i;
            Candidate[] batch = await (from rpm in snapshots
                join host in snapshots on rpm.AgentId equals host.AgentId
                where rpm.Source == InventorySource.LinuxRpm && host.Source == InventorySource.HostSystem && rpm.RowId > cursor &&
                    !unchanged.Any(x => x.DeviceId == rpm.DeviceId && x.AgentId == rpm.AgentId && x.DeviceGeneration == rpm.DeviceGeneration &&
                        x.PackageSnapshotId == rpm.SnapshotId && x.HostSnapshotId == host.SnapshotId)
                orderby rpm.RowId
                select new Candidate(rpm.RowId, rpm.DeviceId, rpm.AgentId, rpm.DeviceGeneration, host.SnapshotId, rpm.SnapshotId))
                .Take(100).ToArrayAsync(token);
            if (batch.Length == 0) return;
            Guid[] ids = batch.Select(x => x.DeviceId).ToArray();
            Domain.Vulnerabilities.VulnerabilityCoverage[] coverage = await db.VulnerabilityCoverage.AsNoTracking()
                .Where(x => ids.Contains(x.DeviceId) && x.MatcherVersion == FedoraRevision.Matcher).ToArrayAsync(token);
            foreach (Candidate candidate in batch)
            {
                cursor = candidate.RowId;
                try
                {
                    InventoryOwner owner = new(candidate.AgentId, candidate.DeviceId, candidate.Generation);
                    HostInventoryEvidence? host = await HostInventory.LoadAsync(db, owner, now, MaximumAge, token);
                    if (host is null || host.SnapshotId != candidate.HostId || FedoraTarget.From(host.Host) is not { } target) continue;
                    bool firstHost = !catalogs.TryGetValue(target, out Active? active);
                    if (firstHost)
                    {
                        if (await resolver.ResolveAsync(owner.DeviceId, token) != owner) continue;
                        catalogs[target] = null;
                        active = await LoadAsync(target, token);
                        catalogs[target] = active;
                    }
                    if (active is null || coverage.Any(x => x.DeviceId == owner.DeviceId && x.AgentId == owner.AgentId &&
                        x.DeviceGeneration == owner.DeviceGeneration && x.SourceId == active.Source.Id && x.RevisionId == active.Activation.RevisionId &&
                        x.HostSnapshotId == host.SnapshotId && x.PackageSnapshotId == candidate.PackagesId)) continue;
                    if (!firstHost && await resolver.ResolveAsync(owner.DeviceId, token) != owner) continue;
                    (LinuxInventoryStatus status, InventorySnapshot? rpm, InventoryChunk[]? chunks) =
                        await LinuxInventory.LoadSourceAsync(db, owner, InventorySource.LinuxRpm, now, MaximumAge, token);
                    if (status != LinuxInventoryStatus.Ready || rpm is not { TotalItems: > 0 } || rpm.SnapshotId != candidate.PackagesId || chunks is null) continue;
                    active.Index ??= (await FedoraRevision.LoadAsync(db, target.Key, active.Source.Id, active.Activation.RevisionId, token))?.Index();
                    if (active.Index is null) continue;
                    List<LinuxPackageFinding> findings = FedoraMatch.Evaluate(chunks.SelectMany(x => x.Items), active.Index, token);
                    LinuxPackageAssessment result = new(LinuxEvaluationStatus.Ready, status, active.Activation.RevisionId,
                        host.SnapshotId, rpm.SnapshotId, findings, active.Source.Id, target.Key, active.Source.Version,
                        active.Activation.Version, Guid.CreateVersion7(), FedoraTarget: target);
                    await new LinuxAssessmentWriter(contexts, owners, clock, notifications, devices, timeline).WriteAsync(owner, result, MaximumAge, token);
                }
                catch (Exception error) when (!token.IsCancellationRequested && error is InvalidDataException or DbException or DbUpdateException)
                {
                    logger.LogWarning(error, "Fedora security assessment failed for {DeviceId}.", candidate.DeviceId);
                }
            }
            if (batch.Length < 100) return;
        }
    }

    private async Task<Active?> LoadAsync(FedoraTarget target, CancellationToken token)
    {
        await new FedoraRefresh(contexts, clients, clock, publication).RefreshAsync(target, token);
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        IntelligenceSource? source = await db.IntelligenceSources.AsNoTracking().SingleOrDefaultAsync(x => x.Key == target.Key && x.Enabled, token);
        DateTimeOffset now = clock.GetUtcNow();
        if (source?.LastSuccessfulCheckAt is not { } last || last > now || last < now.AddSeconds(-source.StaleAfterSeconds)) return null;
        IntelligenceActivation? active = await db.IntelligenceActivations.AsNoTracking().SingleOrDefaultAsync(x => x.SourceId == source.Id, token);
        if (active is null || active.RevisionId != source.LastObservedRevisionId) return null;
        return new(source, active);
    }
}
