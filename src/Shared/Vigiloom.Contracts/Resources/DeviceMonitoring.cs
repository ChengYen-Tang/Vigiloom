namespace Vigiloom.Contracts.Resources;

/// <summary>Reads the resource-owned display context needed by monitoring services.</summary>
public interface IDeviceContextSource
{
    Task<DeviceMonitoringContext> GetContextAsync(Guid id, CancellationToken token);
}

public sealed record PingDeviceSnapshot(Guid Id, byte[] Version, IReadOnlyList<string> Targets);
public sealed record DeviceMonitoringContext(string Name, IReadOnlyList<ResourceGroupSnapshot> Groups);
public sealed record PingTargetVerification(Guid DeviceId, byte[] Version, string Target)
{
    public const int MaximumBatchSize = 8;
}
