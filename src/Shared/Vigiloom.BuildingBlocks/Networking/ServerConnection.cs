using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Vigiloom.BuildingBlocks.Networking;

/// <summary>Connection policy for the administrator-configured central platform.</summary>
public static class ServerConnection
{
    // Only the Agent and Updater use this callback for their configured Gateway.
    private static readonly bool VerifyCertificate =
        bool.TryParse(Environment.GetEnvironmentVariable("VIGILOOM_AGENT_VERIFY_CERTIFICATE"), out bool verify) && verify;

    public static bool IsHttp(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

    public static SocketsHttpHandler CreateHandler(TimeSpan connectionLifetime)
    {
        SocketsHttpHandler handler = new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = connectionLifetime,
            ConnectTimeout = TimeSpan.FromSeconds(10)
        };
        if (!VerifyCertificate)
        {
            // Windows can wait for online chain retrieval before invoking the certificate callback.
            handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy
            {
                DisableCertificateDownloads = true,
                RevocationMode = X509RevocationMode.NoCheck
            };
            handler.SslOptions.RemoteCertificateValidationCallback = AcceptCertificate;
        }
        return handler;
    }

    public static bool AcceptCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
        certificate is not null && (errors & SslPolicyErrors.RemoteCertificateNotAvailable) == 0 &&
        (!VerifyCertificate || errors == SslPolicyErrors.None);
}
