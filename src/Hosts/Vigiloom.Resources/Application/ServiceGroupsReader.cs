using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

/// <summary>Provides the groups associated with an application service to other services.</summary>
public sealed class ServiceGroupsReader(IDbContextFactory<ResourcesDbContext> contexts)
{
    public async Task<IReadOnlyList<ResourceGroupSnapshot>> ReadAsync(Guid serviceId, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        return await ServiceGroupSource.Query(db, serviceId).ToArrayAsync(token);
    }
}
