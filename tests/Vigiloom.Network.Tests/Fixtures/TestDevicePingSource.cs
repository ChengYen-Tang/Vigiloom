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
    public IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync(CancellationToken token) => source.ReadEnabledAsync(token);
    public async Task<bool> IsCurrentAsync(Guid id, byte[] version, string target, CancellationToken token) =>
        await source.VerifyAsync(new(id, version, target), token) is not null;
    public Task<DeviceMonitoringContext> GetContextAsync(Guid id, CancellationToken token) => source.GetContextAsync(id, token);
    public Task<DeviceMonitoringContext?> VerifyAsync(PingTargetVerification target, CancellationToken token) => source.VerifyAsync(target, token);
}
