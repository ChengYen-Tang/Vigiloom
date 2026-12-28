using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Devices;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

public sealed class EsxiCatalog(IDbContextFactory<ResourcesDbContext> contexts)
{
    public async Task<EsxiTarget[]> ActiveEsxiAsync(Guid? after, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<Domain.Device> query = db.Devices.AsNoTracking()
            .Where(device => device.EsxiCredentials != null && device.IsEnabled && !device.IsArchived);
        if (after is Guid cursor) query = query.Where(device => device.Id.CompareTo(cursor) > 0);
        return await query.OrderBy(device => device.Id).Take(EsxiTarget.PageSize)
            .Select(device => new EsxiTarget(device.Id, device.Address, device.Version, device.EsxiCredentials!))
            .ToArrayAsync(token);
    }

    public async Task<bool> ExistsAsync(Guid id, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        return await db.Devices.AnyAsync(device => device.Id == id && device.EsxiCredentials != null, token);
    }

    public async Task<bool> CurrentEsxiAsync(Guid id, byte[] version, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        return await db.Devices.AnyAsync(device => device.Id == id && device.Version == version &&
            device.EsxiCredentials != null && device.IsEnabled && !device.IsArchived, token);
    }
}
