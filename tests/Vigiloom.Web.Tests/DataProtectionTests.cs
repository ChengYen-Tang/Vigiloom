using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class DataProtectionTests
{
    [TestMethod]
    public void KeyRing_PersistsAcrossHosts_IsolatesApplications_AndEncryptsKeys()
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory("vigiloom-dp-test-");
        try
        {
            string keyPath = Path.Combine(directory.FullName, "keys");
            string certificatePath = Path.Combine(directory.FullName, "test.pfx");
            using RSA rsa = RSA.Create(2048);
            CertificateRequest request = new("CN=Vigiloom Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Pfx, "test-only-password"));
            WebApplicationFactory<Program> Factory(string name, string keys, string cert) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Vigiloom:DataProtection:ApplicationName", name);
                builder.UseSetting("Vigiloom:DataProtection:KeyRingPath", keys);
                builder.UseSetting("Vigiloom:DataProtection:CertificatePath", cert);
                builder.UseSetting("Vigiloom:DataProtection:CertificatePassword", "test-only-password");
            });
            string protectedValue;
            using (WebApplicationFactory<Program> first = Factory("test-installation", keyPath, certificatePath))
                protectedValue = first.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Protect("payload");
            string[] keyFiles = Directory.GetFiles(keyPath, "*.xml");
            Assert.HasCount(1, keyFiles);
            XDocument key = XDocument.Load(keyFiles[0]);
            Assert.IsTrue(key.Descendants().Any(element => element.Name.LocalName == "encryptedSecret"));
            string restoredPath = Path.Combine(directory.FullName, "restored-keys");
            string restoredCertificate = Path.Combine(directory.FullName, "restored.pfx");
            Directory.Move(keyPath, restoredPath);
            File.Move(certificatePath, restoredCertificate);
            using (WebApplicationFactory<Program> restarted = Factory("test-installation", restoredPath, restoredCertificate))
                Assert.AreEqual("payload", restarted.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(protectedValue));
            using (WebApplicationFactory<Program> other = Factory("other-installation", restoredPath, restoredCertificate))
                Assert.Throws<CryptographicException>(() => other.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("test").Unprotect(protectedValue));
        }
        finally
        {
            string? tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string? target = Path.GetFullPath(directory.FullName);
            if (!target.StartsWith(tempRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing to remove a test key directory outside the temporary root.");
            directory.Delete(recursive: true);
        }
    }
}
