using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Vigiloom.Gateway.Certificates;

/// <summary>Loads or creates the Gateway certificate when automatic certificates are enabled.</summary>
public sealed class AutomaticCertificate(string path, string? password, TimeProvider? clock = null) : IDisposable
{
    private readonly Lock gate = new();
    private X509Certificate2? current;

    public X509Certificate2 Get()
    {
        lock (gate)
        {
            DateTimeOffset now = (clock ?? TimeProvider.System).GetUtcNow();
            if (current is not null && current.NotAfter.ToUniversalTime() > now.UtcDateTime) return current;
            if (current is null && File.Exists(path))
            {
                current = X509CertificateLoader.LoadPkcs12FromFile(path, password);
                if (current.HasPrivateKey && current.NotAfter.ToUniversalTime() > now.UtcDateTime) return current;
            }

            using RSA key = RSA.Create(2048);
            string name = Dns.GetHostName();
            CertificateRequest request = new($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            SubjectAlternativeNameBuilder names = new();
            names.AddDnsName(name);
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            names.AddIpAddress(IPAddress.IPv6Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
            using X509Certificate2 generated = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
            byte[] bytes = generated.Export(X509ContentType.Pfx, password);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllBytes(path, bytes);
            current?.Dispose();
            current = X509CertificateLoader.LoadPkcs12(bytes, password);
            return current;
        }
    }

    public void Dispose() => current?.Dispose();
}
