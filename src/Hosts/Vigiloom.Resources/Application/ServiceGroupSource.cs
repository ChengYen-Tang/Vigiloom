using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

internal static class ServiceGroupSource
{
    internal static IQueryable<ResourceGroupSnapshot> Query(ResourcesDbContext db, Guid serviceId) =>
                     from member in db.ServiceGroups.AsNoTracking()
                      join item in db.Groups.AsNoTracking() on member.GroupId equals item.Id
                      where member.ServiceId == serviceId
                      orderby item.Name
                      select new ResourceGroupSnapshot(item.Id, item.Name);
}
