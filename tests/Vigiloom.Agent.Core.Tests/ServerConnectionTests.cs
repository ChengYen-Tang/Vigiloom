using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Vigiloom.BuildingBlocks.Networking;
using Vigiloom.Agent.Core.Identity;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class ServerConnectionTests
{
    [TestMethod]
    public void SupportsHttpAndHttps()
    {
        Assert.IsTrue(ServerConnection.IsHttp(new Uri("http://localhost")));
        Assert.IsTrue(ServerConnection.IsHttp(new Uri("https://localhost")));
        Assert.IsFalse(ServerConnection.IsHttp(new Uri("ftp://localhost")));
        Assert.AreEqual("http://localhost:5044/", IdentityClient.NormalizeServer(new Uri("http://localhost:5044")).AbsoluteUri);
        Assert.ThrowsExactly<ArgumentException>(() => IdentityClient.NormalizeServer(new Uri("ftp://localhost")));
    }

    [TestMethod]
    public void DefaultGatewayHandlerDoesNotWaitForOnlineCertificateRetrieval()
    {
        TimeSpan lifetime = TimeSpan.FromMinutes(5);
        using SocketsHttpHandler handler = ServerConnection.CreateHandler(lifetime);
        X509ChainPolicy? policy = handler.SslOptions.CertificateChainPolicy;
        Assert.IsNotNull(policy);
        Assert.IsTrue(policy.DisableCertificateDownloads);
        Assert.AreEqual(X509RevocationMode.NoCheck, policy.RevocationMode);
        Assert.IsNotNull(handler.SslOptions.RemoteCertificateValidationCallback);
        Assert.IsFalse(handler.AllowAutoRedirect);
        Assert.IsFalse(handler.UseCookies);
        Assert.AreEqual(TimeSpan.FromSeconds(10), handler.ConnectTimeout);
        Assert.AreEqual(lifetime, handler.PooledConnectionLifetime);
    }

    [TestMethod]
    public void GatewayAcceptsExpiredAndMismatchedCertificatesByDefaultButRequiresAPeerCertificate()
    {
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(-1));
        Assert.IsTrue(ServerConnection.AcceptCertificate(this, certificate, null,
            SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.IsFalse(ServerConnection.AcceptCertificate(this, null, null, SslPolicyErrors.RemoteCertificateNotAvailable));
    }
}
