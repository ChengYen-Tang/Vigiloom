using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Vigiloom.BuildingBlocks.Networking;

/// <summary>Connection policy for the administrator-configured central platform.</summary>
public static class ServerConnection
{
    // Only the Agent and Updater use this callback for their configured Gateway.
    private static readonly bool SkipCertificateCheck =
        bool.TryParse(Environment.GetEnvironmentVariable("VIGILOOM_AGENT_SKIP_CERTIFICATE_CHECK"), out bool skip) && skip;

    public static bool IsHttp(Uri uri) => uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;

    public static bool AcceptCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null || (errors & SslPolicyErrors.RemoteCertificateNotAvailable) != 0) return false;
        if (errors == SslPolicyErrors.None || SkipCertificateCheck) return true;
        using X509Certificate2 leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        if (!leaf.SubjectName.RawData.AsSpan().SequenceEqual(leaf.IssuerName.RawData)) return false;
        using X509Chain validation = new();
        validation.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        validation.ChainPolicy.CustomTrustStore.Add(leaf);
        validation.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1"));
        validation.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        validation.ChainPolicy.DisableCertificateDownloads = true;
        return validation.Build(leaf);
    }
}
