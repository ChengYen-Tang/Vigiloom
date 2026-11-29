using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Web.Publishing;

/// <summary>Administrator preview of elapsed central Ping buckets after the current publication began.</summary>
internal sealed class DeviceHistoryPreviewReader(RemoteNetworkPublicClient network)
{
    public Task<PublicDeviceHistory?> ReadAsync(Guid id, CancellationToken token) =>
        id.Version == 7 ? network.PreviewAsync(id, token) : Task.FromResult<PublicDeviceHistory?>(null);
}
