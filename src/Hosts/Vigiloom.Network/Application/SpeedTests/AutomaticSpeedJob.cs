using Vigiloom.Infrastructure.Scheduling.Jobs;
using Hangfire;
using Vigiloom.BuildingBlocks.Identifiers;

namespace Vigiloom.Network.Application.SpeedTests;

public sealed class NetworkAutomaticSpeedJob(SpeedQueue queue) : INetworkAutomaticSpeedJob
{
    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(CancellationToken token) => await queue.RequestAsync(ResourceIds.Create(), token);
}
