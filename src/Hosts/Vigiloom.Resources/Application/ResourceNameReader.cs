using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

internal static class ResourceNameReader
{
    public static async Task<IResult> ReadAsync(ResourceNameQuery query, IDbContextFactory<ResourcesDbContext> contexts, CancellationToken token)
    {
        if (query.DeviceIds is null || query.ServiceIds is null || query.DeviceIds.Length + query.ServiceIds.Length > 50)
            return Results.BadRequest();

        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        Dictionary<Guid, string> devices = query.DeviceIds.Length == 0 ? [] :
            await db.Devices.Where(d => query.DeviceIds.Contains(d.Id))
                .Select(d => new { d.Id, d.Name }).ToDictionaryAsync(d => d.Id, d => d.Name, token);
        Dictionary<Guid, string> services = query.ServiceIds.Length == 0 ? [] :
            await db.ApplicationServices.Where(s => query.ServiceIds.Contains(s.Id))
                .Select(s => new { s.Id, s.DisplayName, s.Environment })
                .ToDictionaryAsync(s => s.Id, s => string.IsNullOrEmpty(s.Environment) ? s.DisplayName : $"{s.DisplayName} · {s.Environment}", token);
        return Results.Ok(new ResourceNames(devices, services));
    }
}
