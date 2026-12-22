using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Resources.AgentPackages;

using Vigiloom.Resources.Application;

namespace Vigiloom.Resources.Application.AgentPackages;

/// <summary>Owns desired Agent versions and publishes changes for delivery to the Agent.</summary>
public sealed partial class AgentAssignments(IDbContextFactory<ResourcesDbContext> contexts, IPackageLibraryTransport files,
    ResourceWork outbox, TimeProvider clock, IHostAgentVersion? host = null)
{
    private sealed record Assignment(Guid? UpdateId, Guid? PackageId, DateTimeOffset AssignedAt, byte[] Version, AgentPackage? Package);

    public async Task<AgentVersionAssignmentView?> GetAsync(Guid agentId, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        if (!await EligibleAgents(db).AnyAsync(a => a.Id == agentId, token)) return null;
        Assignment? row = await (from assignment in db.AgentVersionAssignments.AsNoTracking()
            join package in db.AgentPackages.AsNoTracking() on assignment.PackageId equals package.Id into packages
            from package in packages.DefaultIfEmpty()
            where assignment.AgentId == agentId
            select new Assignment(assignment.UpdateId, assignment.PackageId, assignment.AssignedAt, assignment.Version, package)).SingleOrDefaultAsync(token);
        AgentVersionObservation? observation = host is null ? null : await host.GetAsync(agentId, token);
        List<AgentUpdateResultView> recent = [];
        if (observation?.RecentReceipts is { Count: > 0 } receipts)
        {
            Guid[] ids = receipts.Select(item => item.UpdateId).ToArray();
            Dictionary<Guid, AgentUpdateTarget> versions = await db.AgentUpdateTargets.AsNoTracking()
                .Where(item => item.AgentId == agentId && ids.Contains(item.Id))
                .ToDictionaryAsync(item => item.Id, token);
            foreach (AgentUpdateReceiptView item in receipts)
                if (versions.TryGetValue(item.UpdateId, out AgentUpdateTarget? target))
                    recent.Add(new(item.UpdateId, target.Version, item.Result, item.OccurredAt, item.ReceivedAt, item.RetryAllowed, item.Failure)
                        { RuntimeIdentifier = target.RuntimeIdentifier });
        }
        AgentUpdateResultView? latest = recent.FirstOrDefault() ?? observation?.LatestResult;
        if (row is null) return new(agentId, null, null, null, default, "", false,
            observation?.ReportedVersion, observation?.ReportedRuntimeIdentifier, observation?.ReportedAt, latest)
            { RecentResults = recent, CpuFeatures = observation?.CpuFeatures };
        return new(agentId, row.PackageId, row.Package?.Version, row.Package?.RuntimeIdentifier, row.AssignedAt,
            Convert.ToBase64String(row.Version), row.Package is not null && files.IsCached(row.Package.Sha256, row.Package.ManifestSha256),
            observation?.ReportedVersion, observation?.ReportedRuntimeIdentifier, observation?.ReportedAt, latest)
            { UpdateId = row.UpdateId, RecentResults = recent, CpuFeatures = observation?.CpuFeatures };
    }

    public async Task<AgentVersionTarget?> GetTargetAsync(Guid agentId, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        var row = await (from agent in EligibleAgents(db)
            join assignment in db.AgentVersionAssignments.AsNoTracking() on agent.Id equals assignment.AgentId
            join package in db.AgentPackages.AsNoTracking() on assignment.PackageId equals package.Id
            where agent.Id == agentId && assignment.UpdateId != null
            select new { assignment.UpdateId, assignment.Version, Package = package }).SingleOrDefaultAsync(token);
        return row is null || !files.IsCached(row.Package.Sha256, row.Package.ManifestSha256) ? null :
            new AgentVersionTarget(row.UpdateId!.Value, row.Package.Id, row.Package.Version, row.Package.RuntimeIdentifier,
                row.Package.ManifestSha256, Convert.ToBase64String(row.Version));
    }

    public async Task<RecordedAgentUpdateTarget?> GetRecordedTargetAsync(Guid agentId, Guid updateId, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        return await (from agent in EligibleAgents(db)
            join target in db.AgentUpdateTargets.AsNoTracking() on agent.Id equals target.AgentId
            where agent.Id == agentId && target.Id == updateId
            select new RecordedAgentUpdateTarget(target.Id, target.AgentId, target.PackageId, target.Version,
                target.RuntimeIdentifier, target.ManifestSha256, target.AssignedAt)).SingleOrDefaultAsync(token);
    }

    public async Task<VersionAssignmentResult> SetAsync(Guid agentId, AgentVersionAssignmentCommand request, CancellationToken token)
        => await SetCoreAsync(agentId, request, null, null, token);

    private async Task<VersionAssignmentResult> SetCoreAsync(Guid agentId, AgentVersionAssignmentCommand request,
        FleetRuntime? runtime, HashSet<Guid>? retries, CancellationToken token)
    {
        if (agentId == Guid.Empty || request.ActorId == Guid.Empty || request.PackageId == Guid.Empty) return VersionAssignmentResult.NotFound;
        byte[] expected;
        try { expected = Convert.FromBase64String(request.Revision); }
        catch (Exception error) when (error is FormatException or ArgumentNullException) { return VersionAssignmentResult.Conflict; }
        if (expected.Length is not (0 or 8)) return VersionAssignmentResult.Conflict;
        AgentVersionObservation? observed = runtime is null && request.PackageId.HasValue && host is not null ? await host.GetAsync(agentId, token) : null;
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        RegisteredAgent? agent = await db.Agents.AsNoTracking().SingleOrDefaultAsync(a => a.Id == agentId && a.RevokedAt == null, token);
        if (agent is null) return VersionAssignmentResult.NotFound;
        Device? device = await db.Devices.FromSql($"SELECT * FROM [resources].[Devices] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {agent.DeviceId}")
            .SingleOrDefaultAsync(token);
        RegisteredAgent? currentAgent = await db.Agents.FromSql($"SELECT * FROM [resources].[Agents] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {agentId}")
            .AsNoTracking().SingleOrDefaultAsync(token);
        if (device is null || device.IsArchived || !device.IsEnabled || !device.DeepMonitoring || currentAgent is null ||
            currentAgent.RevokedAt is not null || currentAgent.DeviceId != device.Id || device.AgentAuthorizationGeneration != currentAgent.DeviceGeneration)
            return VersionAssignmentResult.Conflict;
        AgentVersionAssignment? assignment = await db.AgentVersionAssignments.SingleOrDefaultAsync(a => a.AgentId == agentId, token);
        if (assignment is null ? expected.Length != 0 : !expected.AsSpan().SequenceEqual(assignment.Version)) return VersionAssignmentResult.Conflict;
        Guid? previousPackageId = assignment?.PackageId;
        if (request.PackageId is { } packageId)
        {
            AgentPackage? package = await db.AgentPackages.FromSql($"SELECT * FROM [resources].[AgentPackages] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {packageId}")
                .SingleOrDefaultAsync(token);
            if (package is null || !files.IsCached(package.Sha256, package.ManifestSha256) ||
                !AgentPlatform.CanAssign(runtime?.Platform ?? observed?.ReportedRuntimeIdentifier, runtime?.Cpu ?? observed?.CpuFeatures, package.RuntimeIdentifier) ||
                runtime is not null && (runtime.Version == package.Version || previousPackageId == package.Id &&
                    !(assignment?.UpdateId is Guid id && retries?.Contains(id) == true)))
                return VersionAssignmentResult.Conflict;
            if (assignment is null) db.AgentVersionAssignments.Add(assignment = new AgentVersionAssignment { AgentId = agentId });
            assignment.PackageId = package.Id;
            assignment.UpdateId = Guid.CreateVersion7();
            assignment.AssignedBy = request.ActorId;
            assignment.AssignedAt = clock.GetUtcNow();
            db.AgentUpdateTargets.Add(new AgentUpdateTarget { Id = assignment.UpdateId.Value, AgentId = agentId, PackageId = package.Id,
                Version = package.Version, RuntimeIdentifier = package.RuntimeIdentifier, ManifestSha256 = package.ManifestSha256, AssignedAt = assignment.AssignedAt });
        }
        else
        {
            if (assignment?.PackageId is null) return VersionAssignmentResult.Saved;
            assignment.PackageId = null;
            assignment.UpdateId = null;
            assignment.AssignedBy = request.ActorId;
            assignment.AssignedAt = clock.GetUtcNow();
        }
        try
        {
            await db.SaveChangesAsync(token);

            await outbox.PublishAsync(db, new AgentAssignmentChanged(agentId, assignment.UpdateId), token);
            await outbox.PublishAsync(db, new AgentVersionAssignmentAudit(device.Id, agentId, request.ActorId,
                previousPackageId, assignment.PackageId, assignment.AssignedAt), token);
            await db.Database.CurrentTransaction!.CommitAsync(token);
            return VersionAssignmentResult.Saved;
        }
        catch (DbUpdateConcurrencyException) { return VersionAssignmentResult.Conflict; }
    }

    private static IQueryable<RegisteredAgent> EligibleAgents(ResourcesDbContext db) =>
        from agent in db.Agents.AsNoTracking()
        join device in db.Devices.AsNoTracking() on agent.DeviceId equals device.Id
        where agent.RevokedAt == null && !device.IsArchived && device.IsEnabled && device.DeepMonitoring &&
            device.AgentAuthorizationGeneration == agent.DeviceGeneration
        select agent;
}
