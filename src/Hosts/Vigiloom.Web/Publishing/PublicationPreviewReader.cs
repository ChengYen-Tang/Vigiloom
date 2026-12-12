using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Devices;

namespace Vigiloom.Web.Publishing;

internal sealed class PublicationPreviewReader(IDeviceManagement devices, IPingStatusReader ping,
    RemotePublicationManagement settings, Vigiloom.Web.ServiceDetails.ServiceQueries services)
{
    public async Task<PublicationPreview?> ReadAsync(PublicationResourceKind kind, Guid id, CancellationToken token)
    {
        string name = kind switch { PublicationResourceKind.Device => "devices", PublicationResourceKind.Service => "services", PublicationResourceKind.Group => "groups", _ => "" };
        if (await settings.GetAsync(name, id, token) is null) return null;
        if (kind == PublicationResourceKind.Device)
        {
            DeviceDetails? device = await devices.GetAsync(id, token);
            if (device is null || device.Archived) return null;
            if (!device.Enabled) return new("Unknown", null);
            PingTargetStatus? status = (await ping.GetStatusAsync(id, [device.Address], device.Version, token)).Targets[0];
            return new(status.State switch { Reachability.Reachable => "Operational", Reachability.Unreachable => "Unavailable", _ => "Unknown" },
                status.State == Reachability.Reachable && status.LastOutcome == PingOutcome.Success && !status.Stale ? status.LatencyMilliseconds : null, status.MeasuredAt);
        }
        if (kind == PublicationResourceKind.Service)
        {
            ServiceHealthStatus? result = await services.StatusAsync(id, token);
            return result is null ? null : new(result.State switch
            { ServiceHealthState.Healthy => "Healthy", ServiceHealthState.Degraded => "Degraded", ServiceHealthState.Unhealthy => "Unhealthy", _ => "Unknown" }, null);
        }
        return new("Group", null);
    }
}
