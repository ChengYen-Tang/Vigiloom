using Vigiloom.Contracts.Resources;

namespace Vigiloom.Contracts.Network;

public interface IPingStatusReader
{
    Task<DevicePingStatus> GetStatusAsync(Guid id, IReadOnlyList<string> targets, string deviceVersion, CancellationToken token);
    Task<IReadOnlyDictionary<Guid, DevicePingStatus>> GetStatusesAsync(IReadOnlyList<PingDeviceSnapshot> devices, CancellationToken token);

    async Task<IReadOnlyDictionary<Guid, PingOverviewStatus>> GetOverviewAsync(IReadOnlyList<PingDeviceSnapshot> devices, CancellationToken token)
    {
        IReadOnlyDictionary<Guid, DevicePingStatus> statuses = await GetStatusesAsync(devices, token);
        return PingOverviewStatus.FromStatuses(statuses);
    }
}

public sealed record PingStatusRequest(Guid DeviceId, IReadOnlyList<string> Targets, string DeviceVersion);

/// <summary>The highest-priority Ping target shown for a device in the aggregated overview.</summary>
public sealed record PingOverviewStatus(string Target, Reachability State, string DisplayState, DateTimeOffset? MeasuredAt)
{
    public static int Priority(Reachability state) => state switch { Reachability.Unreachable => 0, Reachability.Unknown => 1, _ => 2 };

    public static IReadOnlyDictionary<Guid, PingOverviewStatus> FromStatuses(IReadOnlyDictionary<Guid, DevicePingStatus> statuses)
    {
        Dictionary<Guid, PingOverviewStatus> result = new(statuses.Count);
        foreach ((Guid id, DevicePingStatus device) in statuses)
        {
            PingTargetStatus? target = device.Targets.MinBy(item => Priority(item.State));
            if (target is not null) result.Add(id, new(target.Target, target.State, target.DisplayState, target.MeasuredAt));
        }
        return result;
    }
}
