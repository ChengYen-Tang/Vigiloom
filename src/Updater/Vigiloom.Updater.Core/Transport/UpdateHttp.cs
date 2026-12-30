using Vigiloom.BuildingBlocks.Networking;

namespace Vigiloom.Updater.Core.Packages;

internal static class UpdateHttp
{
    internal static readonly HttpClient Client = new(ServerConnection.CreateHandler(TimeSpan.FromMinutes(10)))
        { Timeout = Timeout.InfiniteTimeSpan };
}
