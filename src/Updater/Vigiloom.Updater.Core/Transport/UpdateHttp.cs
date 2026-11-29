using Vigiloom.UpdateSecurity;

namespace Vigiloom.Updater.Core.Packages;

internal static class UpdateHttp
{
    internal static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        SslOptions = new() { RemoteCertificateValidationCallback = Vigiloom.BuildingBlocks.Networking.ServerConnection.AcceptCertificate },
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    }) { Timeout = Timeout.InfiniteTimeSpan };
}
