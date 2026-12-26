using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Web.Publishing;

internal sealed class PublicDeviceHistoryReader(RemoteNetworkPublicClient network)
{
    public static bool Valid(DateTimeOffset from, DateTimeOffset to) => from.Offset == TimeSpan.Zero && to.Offset == TimeSpan.Zero &&
        from < to && to - from <= TimeSpan.FromDays(7);

    public Task<PublicLatencyBucket[]?> LatencyAsync(Guid[] ids, DateTimeOffset from, DateTimeOffset to, CancellationToken token) =>
        network.LatencyAsync(ids, from, to, token);

    public Task<PublicDeviceHistory?> ReadAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token)
    {
        if (id.Version != 7) return Task.FromResult<PublicDeviceHistory?>(null);
        if (!Valid(from, to)) throw new ArgumentException("A UTC history window of at most seven days is required.");
        return network.HistoryAsync(id, from, to, token);
    }
}
