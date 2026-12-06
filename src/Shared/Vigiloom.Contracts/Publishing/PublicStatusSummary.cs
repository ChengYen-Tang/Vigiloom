namespace Vigiloom.Contracts.Publishing;

public sealed record PublicStatusSummary(int Devices, int OfflineDevices, int Services, int AffectedServices)
{
    public int? ReachableDevices { get; init; }
    public int? HealthyServices { get; init; }

    public static bool IsOffline(PublicDevice device) => device.State == "Unavailable";
    public static bool IsAffected(PublicService service) => service.State is "Unhealthy" or "Degraded";
    public static bool IsReachable(PublicDevice device) => device.State == "Operational";
    public static bool IsHealthy(PublicService service) => service.State == "Healthy";

    public static PublicStatusSummary From(IReadOnlyCollection<PublicDevice> devices, IReadOnlyCollection<PublicService> services) =>
        new(devices.Count, devices.Count(IsOffline), services.Count, services.Count(IsAffected))
        {
            ReachableDevices = devices.Count(IsReachable),
            HealthyServices = services.Count(IsHealthy)
        };
}
