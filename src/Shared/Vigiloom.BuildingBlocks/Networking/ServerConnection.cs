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

    public static bool AcceptCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors) =>
        certificate is not null && (errors & SslPolicyErrors.RemoteCertificateNotAvailable) == 0 &&
        (!VerifyCertificate || errors == SslPolicyErrors.None);
}
