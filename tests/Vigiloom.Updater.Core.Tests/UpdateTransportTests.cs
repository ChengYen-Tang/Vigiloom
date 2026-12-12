using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Vigiloom.Updater.Core.Packages;

namespace Vigiloom.Updater.Core.Tests;

[TestClass]
public sealed class UpdateTransportTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UpdaterConnectsToHttpAndSelfSignedHttps(bool https)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        SubjectAlternativeNameBuilder names = new();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using X509Certificate2 generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            async Task ServeAsync()
            {
                using TcpClient connection = await listener.AcceptTcpClientAsync(timeout.Token);
                await using NetworkStream network = connection.GetStream();
                Stream stream = network;
                if (https)
                {
                    SslStream tls = new(network);
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, timeout.Token);
                    stream = tls;
                }
                using StreamReader reader = new(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(timeout.Token))) { }
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nOK"), timeout.Token);
                await stream.FlushAsync(timeout.Token);
                if (https) await stream.DisposeAsync();
            }
            Task serve = ServeAsync();
            using HttpResponseMessage response = await UpdateHttp.Client.GetAsync($"{(https ? "https" : "http")}://127.0.0.1:{port}/", timeout.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.AreEqual("OK", await response.Content.ReadAsStringAsync(timeout.Token));
            await serve;
        }
        finally { listener.Stop(); }
    }
}
