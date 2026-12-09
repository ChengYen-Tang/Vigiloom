using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;
using Vigiloom.Network.Application;
using Vigiloom.Resources.Application;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Network.Tests.Fixtures;

/// <summary>Exercises the Resources-owned query boundary without sharing Network's transaction.</summary>
internal sealed class TestDevicePingSource(IDbContextFactory<ResourcesDbContext> contexts) : IDevicePingSource
{
    private readonly DevicePingSource source = new(contexts);
    public IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync(CancellationToken token, Guid? deviceId = null) =>
        source.ReadEnabledAsync(token, deviceId);
    public Task<bool> IsCurrentAsync(Guid id, byte[] version, string target, CancellationToken token) =>
        source.IsCurrentAsync(new(id, version, target), token);
    public async Task<bool[]> GetCurrentAsync(IReadOnlyList<PingTargetVerification> targets, CancellationToken token)
    {
        bool[] current = new bool[targets.Count];
        foreach (int position in await source.CurrentPositionsAsync(targets, token))
            current[position] = true;
        return current;
    }
    public Task<DeviceMonitoringContext> GetContextAsync(Guid id, CancellationToken token) => source.GetContextAsync(id, token);
    public Task<DeviceMonitoringContext?> VerifyAsync(PingTargetVerification target, CancellationToken token) => source.VerifyAsync(target, token);
}
