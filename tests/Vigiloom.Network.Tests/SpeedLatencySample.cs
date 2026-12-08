using NetPace.Core;

namespace Vigiloom.Network.Tests;

internal static class SpeedLatencySample
{
    internal static LatencyTestResult Create(IServer server, long milliseconds) => new()
    {
        Server = server,
        LatencyMilliseconds = milliseconds,
        MinimumLatencyMilliseconds = milliseconds,
        MaximumLatencyMilliseconds = milliseconds,
        JitterMilliseconds = 0
    };
}
