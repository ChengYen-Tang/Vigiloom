using Vigiloom.Contracts.Groups;

namespace Vigiloom.Infrastructure.Clients.Resources;

public interface IServiceMembership
{
    Task<ServiceGroupLinkPage> ListGroupsAsync(Guid serviceId, int page, CancellationToken token);
    Task<GroupServicePage> ListAsync(Guid? groupId, bool ungrouped, bool? member, string? search, int page, CancellationToken token, bool excludeSelf = false, bool archived = false);
    Task<GroupServiceOverviewPage> ListForOverviewAsync(Guid? groupId, int page, CancellationToken token);
    Task<GroupResult> ChangeAsync(Guid id, GroupMembershipChange change, Guid actor, CancellationToken token);
}
