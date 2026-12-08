using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

public sealed class GroupMembersReader(IDbContextFactory<ResourcesDbContext> contexts)
{
    public async Task<GroupMembers?> GetAsync(Guid groupId, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        if (!await db.Groups.AsNoTracking().AnyAsync(group => group.Id == groupId, token)) return null;
        return await ReadMembersAsync(db, groupId, token);
    }

    public async Task<GroupMembers?> GetSelfAsync(CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        Guid? self = await db.Groups.AsNoTracking().Where(group => group.Name == SelfServiceRegistration.GroupName)
            .Select(group => (Guid?)group.Id).SingleOrDefaultAsync(token);
        return self is Guid id ? await ReadMembersAsync(db, id, token) : null;
    }

    private static async Task<GroupMembers> ReadMembersAsync(ResourcesDbContext db, Guid groupId, CancellationToken token)
    {
        Guid[] devices = await db.DeviceGroups.AsNoTracking().Where(member => member.GroupId == groupId)
            .Select(member => member.DeviceId).ToArrayAsync(token);
        Guid[] services = await db.ServiceGroups.AsNoTracking().Where(member => member.GroupId == groupId)
            .Select(member => member.ServiceId).ToArrayAsync(token);
        return new(groupId, devices, services);
    }
}
