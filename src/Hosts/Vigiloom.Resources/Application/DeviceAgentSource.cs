using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

public sealed class DeviceAgentSource(IDbContextFactory<ResourcesDbContext> contexts)
{
    public async Task<DeviceAgentState?> GetAsync(Guid deviceId, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        return await db.Devices.AsNoTracking().Where(x => x.Id == deviceId && x.EsxiCredentials == null)
            .Select(x => new DeviceAgentState(x.Id, x.AgentAuthorizationGeneration, x.DeepMonitoring && x.IsEnabled && !x.IsArchived))
            .SingleOrDefaultAsync(token);
    }

}
