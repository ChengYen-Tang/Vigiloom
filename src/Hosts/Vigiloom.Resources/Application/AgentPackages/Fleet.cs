using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Devices;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application.AgentPackages;

public sealed partial class AgentAssignments
{
    private sealed record Candidate(Guid Agent, DateTimeOffset Registered, Guid Device, string Name, string Address,
        byte[]? Revision, Guid? Update, Guid? Current, string? Target, DateTimeOffset? AssignedAt);

    public async Task<FleetPage> ReadFleetAsync(FleetQuery query, CancellationToken token)
    {
        int pageSize = query.Selection ? 200 : 25;
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<RegisteredAgent> agents = EligibleAgents(db);
        if (query.Group is Guid group)
            agents = agents.Where(a => db.DeviceGroups.Any(g => g.DeviceId == a.DeviceId && g.GroupId == group));
        IQueryable<Device> devices = db.Devices.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(query.Search))
            devices = devices.Where(d => d.Name.Contains(query.Search) || d.Address.Contains(query.Search));
        IQueryable<Candidate> candidates =
            from agent in agents
            join device in devices on agent.DeviceId equals device.Id
            join assignment in db.AgentVersionAssignments on agent.Id equals assignment.AgentId into assignments
            from current in assignments.DefaultIfEmpty()
            from target in db.AgentUpdateTargets.Where(t => t.AgentId == agent.Id && (query.History || t.Id == current.UpdateId)).DefaultIfEmpty()
            where !query.History || target != null
            orderby query.History ? target.AssignedAt : agent.CreatedAt descending, agent.Id, target.Id
            select new Candidate(agent.Id, agent.CreatedAt, device.Id, device.Name, device.Address, current.Version,
                (Guid?)target.Id, current.UpdateId, target.Version, (DateTimeOffset?)target.AssignedAt);

        List<FleetRow> rows = [];
        int offset = query.Offset;
        bool filtered = query.Platform is not null || query.Connection.HasValue || query.Version is not null;
        int take = filtered ? 128 : pageSize + 1;
        int? next = null;
        while (rows.Count <= pageSize)
        {
            Candidate[] batch = await candidates.Skip(offset).Take(take).ToArrayAsync(token);
            if (batch.Length == 0) break;
            FleetObservations observations = await host!.ReadFleetAsync(new(
                batch.Select(x => x.Agent).Distinct().ToArray(),
                batch.Where(x => x.Update.HasValue).Select(x => x.Update!.Value).ToArray()), token);
            Dictionary<Guid, FleetRuntime> runtimes = observations.Runtimes.ToDictionary(x => x.AgentId);
            Dictionary<Guid, AgentUpdateReceiptView> receipts = observations.Receipts.ToDictionary(x => x.UpdateId);
            foreach (Candidate candidate in batch)
            {
                FleetRuntime? runtime = runtimes.GetValueOrDefault(candidate.Agent);
                AgentConnectionState state = AgentConnectionStatus.Evaluate(candidate.Registered, runtime?.Heartbeat,
                    Math.Max(90, (runtime?.Interval ?? 30) * 3), clock.GetUtcNow());
                offset++;
                if (query.Platform is not null && runtime?.Platform?.StartsWith(query.Platform, StringComparison.Ordinal) != true ||
                    query.Version is not null && runtime?.Version != query.Version ||
                    query.Connection.HasValue && query.Connection != state) continue;
                if (rows.Count == pageSize) { next = offset - 1; break; }
                rows.Add(new(candidate.Agent, candidate.Device, candidate.Name, candidate.Address,
                    Convert.ToBase64String(candidate.Revision ?? []), runtime, state, candidate.Target,
                    candidate.AssignedAt, candidate.Update == candidate.Current,
                    candidate.Update is Guid update ? receipts.GetValueOrDefault(update) : null));
            }
            if (next.HasValue || batch.Length < take) break;
        }
        if (query.Selection) return new([.. rows], next, [], []);
        FleetGroup[] groups = await db.Groups.AsNoTracking().OrderBy(g => g.Name)
            .Select(g => new FleetGroup(g.Id, g.Name)).ToArrayAsync(token);
        AgentPackage[] packages = query.History ? [] : await db.AgentPackages.AsNoTracking().OrderByDescending(p => p.RowId).ToArrayAsync(token);
        return new([.. rows], next, groups, packages.Where(p => files.IsCached(p.Sha256, p.ManifestSha256))
            .Select(p => new FleetPackage(p.Id, p.Version, p.RuntimeIdentifier)).ToArray());
    }

    public async Task<FleetOutcome[]> AssignFleetAsync(FleetCommand request, CancellationToken token)
    {
        Guid[] agents = request.Changes.Select(x => x.AgentId).ToArray();
        Guid[] current;
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
            current = await db.AgentVersionAssignments.Where(x => agents.Contains(x.AgentId) && x.UpdateId.HasValue)
                .Select(x => x.UpdateId!.Value).ToArrayAsync(token);
        FleetObservations observed = await host!.ReadFleetAsync(new(agents, current), token);
        HashSet<Guid> retries = observed.Receipts.Where(FleetRow.CanRetry).Select(x => x.UpdateId).ToHashSet();
        Dictionary<Guid, FleetRuntime> runtimes = observed.Runtimes.ToDictionary(x => x.AgentId);
        List<FleetOutcome> results = [];
        foreach (FleetChange change in request.Changes)
        {
            VersionAssignmentResult result = runtimes.TryGetValue(change.AgentId, out FleetRuntime? runtime) && runtime.Platform is not null
                ? await SetCoreAsync(change.AgentId, new(change.PackageId, change.Revision, request.ActorId), runtime, retries, token)
                : VersionAssignmentResult.Conflict;
            results.Add(new(change.AgentId, result));
        }
        return [.. results];
    }
}
