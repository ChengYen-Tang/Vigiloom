using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Web.Publishing;

/// <summary>Reads published status through the owning services.</summary>
internal sealed class PublicReader(RemotePublicReader remote)
{
    public const int MaximumPage = 1000;

    public Task<PublicPage<PublicGroup>> GroupsAsync(string? search, int page, CancellationToken token) => remote.GroupsAsync(search, page, token);
    public Task<PublicGroup?> GroupAsync(Guid id, CancellationToken token) =>
        id.Version == 7 ? remote.GroupAsync(id, token) : Task.FromResult<PublicGroup?>(null);
    public Task<PublicPage<PublicDevice>> DevicesAsync(string? search, int page, Guid? groupId, CancellationToken token) => remote.DevicesAsync(search, page, groupId, token);
    public Task<PublicDevice?> DeviceAsync(Guid id, CancellationToken token) =>
        id.Version == 7 ? remote.DeviceAsync(id, token) : Task.FromResult<PublicDevice?>(null);
    public Task<PublicPage<PublicService>> ServicesAsync(string? search, int page, Guid? groupId, CancellationToken token) => remote.ServicesAsync(search, page, groupId, token);
    public Task<PublicService?> ServiceAsync(Guid id, CancellationToken token) =>
        id.Version == 7 ? remote.ServiceAsync(id, token) : Task.FromResult<PublicService?>(null);
}
