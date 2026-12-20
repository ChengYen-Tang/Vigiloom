using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

public sealed class NetworkInventory(IDbContextFactory<ResourcesDbContext> contexts, TimeProvider clock, DeviceChangeOutbox? changes = null)
{
    internal static async Task<NetworkAdapterInfo[]> ReadAsync(ResourcesDbContext db, Device device, CancellationToken token, bool forUpdate = false)
    {
        if (!device.DeepMonitoring) return [];
        IQueryable<RegisteredAgent> agents = forUpdate
            ? db.Agents.FromSqlRaw("SELECT * FROM [resources].[Agents] WITH (UPDLOCK, HOLDLOCK)")
            : db.Agents.AsNoTracking();
        string? json = await agents.Where(agent => agent.DeviceId == device.Id && agent.DeviceGeneration == device.AgentAuthorizationGeneration &&
            agent.RevokedAt == null).Select(agent => agent.NetworkAdaptersJson).SingleOrDefaultAsync(token);
        return json is null ? [] : JsonSerializer.Deserialize<NetworkAdapterInfo[]>(json) ?? [];
    }

    public async Task ApplyAsync(AgentNetworkReported report, NetworkInventorySnapshot snapshot, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        RegisteredAgent? agent = await db.Agents.FromSql($"SELECT * FROM [resources].[Agents] WITH (UPDLOCK) WHERE [Id]={report.AgentId}")
            .SingleOrDefaultAsync(token);
        if (agent is null || agent.RevokedAt.HasValue || agent.DeviceId != report.DeviceId ||
            agent.DeviceGeneration != report.DeviceGeneration || agent.NetworkGeneration >= snapshot.Generation) return;
        Device? device = await db.Devices.SingleOrDefaultAsync(item => item.Id == agent.DeviceId, token);
        if (device is null || device.IsArchived || !device.DeepMonitoring || device.AgentAuthorizationGeneration != agent.DeviceGeneration) return;
        agent.NetworkGeneration = snapshot.Generation;
        agent.NetworkAdaptersJson = JsonSerializer.Serialize(snapshot.Adapters);
        if (AdapterPlan.Read(device.AdapterPlanJson) is { } plan)
        {
            AdapterPlan updated = plan.Resolve(snapshot.Adapters);
            string json = JsonSerializer.Serialize(updated);
            if (json != device.AdapterPlanJson)
            {
                device.AdapterPlanJson = json;
                string[] targets = updated.ByAddress.Keys.ToArray();
                device.Update(device.Name, targets.FirstOrDefault() ?? "", device.DeepMonitoring, device.IsEnabled, clock.GetUtcNow());
                await ReplaceTargetsAsync(db, device.Id, targets.Skip(1), token);
                if (changes is not null)
                {
                    await changes.CommitAsync(db, device, token);
                    return;
                }
            }
        }
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
    }

    internal static async Task ReplaceTargetsAsync(ResourcesDbContext db, Guid id, IEnumerable<string> targets, CancellationToken token)
    {
        List<DeviceTarget> existing = await db.DeviceTargets.Where(x => x.DeviceId == id).ToListAsync(token);
        HashSet<string> desired = targets.ToHashSet(StringComparer.Ordinal);
        foreach (DeviceTarget target in existing)
            if (!desired.Remove(target.Address)) db.DeviceTargets.Remove(target);
        db.DeviceTargets.AddRange(desired.Select(address => new DeviceTarget(id, address)));
    }
}
