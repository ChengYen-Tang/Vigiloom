using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Vigiloom.Gateway.Certificates;

namespace Vigiloom.Gateway.Tests;

[TestClass]
public sealed class AutomaticCertificateTests
{
    [TestMethod]
    public void CreatesReusesAndReplacesExpiredCertificate()
    {
        var directory = Directory.CreateTempSubdirectory("vigiloom-gateway-certificate-");
        try
        {
            var path = Path.Combine(directory.FullName, "gateway.pfx");
            string first;
            using (var certificates = new AutomaticCertificate(path, null))
            {
                first = certificates.Get().Thumbprint;
                Assert.AreEqual(first, certificates.Get().Thumbprint);
            }
            using (var certificates = new AutomaticCertificate(path, null))
                Assert.AreEqual(first, certificates.Get().Thumbprint);

            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=expired", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            string expiredThumbprint;
            using (var expired = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(-1)))
            {
                expiredThumbprint = expired.Thumbprint;
                File.WriteAllBytes(path, expired.Export(X509ContentType.Pfx));
            }
            using var renewed = new AutomaticCertificate(path, null);
            Assert.AreNotEqual(expiredThumbprint, renewed.Get().Thumbprint);
            Assert.IsGreaterThan(DateTime.UtcNow, renewed.Get().NotAfter.ToUniversalTime());

            var clock = new TestClock(DateTimeOffset.UtcNow);
            using var running = new AutomaticCertificate(path, null, clock);
            var beforeExpiry = running.Get().Thumbprint;
            clock.Now = clock.Now.AddYears(2);
            Assert.AreNotEqual(beforeExpiry, running.Get().Thumbprint);
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
