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
        DirectoryInfo directory = Directory.CreateTempSubdirectory("vigiloom-gateway-certificate-");
        try
        {
            string path = Path.Combine(directory.FullName, "gateway.pfx");
            string first;
            using (AutomaticCertificate certificates = new(path, null))
            {
                first = certificates.Get().Thumbprint;
                Assert.AreEqual(first, certificates.Get().Thumbprint);
            }
            using (AutomaticCertificate certificates = new(path, null))
                Assert.AreEqual(first, certificates.Get().Thumbprint);

            using RSA key = RSA.Create(2048);
            CertificateRequest request = new("CN=expired", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            string expiredThumbprint;
            using (X509Certificate2 expired = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(-1)))
            {
                expiredThumbprint = expired.Thumbprint;
                File.WriteAllBytes(path, expired.Export(X509ContentType.Pfx));
            }
            using AutomaticCertificate renewed = new(path, null);
            Assert.AreNotEqual(expiredThumbprint, renewed.Get().Thumbprint);
            Assert.IsGreaterThan(DateTime.UtcNow, renewed.Get().NotAfter.ToUniversalTime());

            TestClock? clock = new(DateTimeOffset.UtcNow);
            using AutomaticCertificate running = new(path, null, clock);
            string beforeExpiry = running.Get().Thumbprint;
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
