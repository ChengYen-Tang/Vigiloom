using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Vigiloom.Agent.Hosting;

namespace Vigiloom.Agent.Tests;

[TestClass]
public sealed class GatewayWebSocketTests(TestContext context)
{
    [TestMethod]
    public async Task ReconnectUsesCurrentCredentialOverSelfSignedTls()
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        CancellationToken token = timeout.Token;
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=container", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        Uri address = new($"wss://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/api/v1/agent/channel");
        using HttpMessageInvoker transport = new(AgentHost.CreateHandler());
        foreach (string credential in new[] { "first", "replacement" })
        {
            Task<string[]> received = RejectUpgradeAsync();
            WebSocketException error = await Assert.ThrowsAsync<WebSocketException>(async () =>
            {
                using WebSocket socket = await AgentConnectionWorker.ConnectAsync(address, transport, credential, token);
            });
            Assert.AreEqual(WebSocketError.NotAWebSocket, error.WebSocketErrorCode);
            string[] headers = await received;
            Assert.AreEqual($"Authorization: Bearer {credential}", headers.Single(h => h.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)));
            Assert.AreEqual("GET /api/v1/agent/channel HTTP/1.1", headers[0]);
        }

        async Task<string[]> RejectUpgradeAsync()
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(token);
            await using SslStream stream = new(client.GetStream());
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, token);
            using StreamReader reader = new(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            List<string> headers = [];
            while (await reader.ReadLineAsync(token) is { Length: > 0 } line) headers.Add(line);
            await stream.WriteAsync("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
            return headers.ToArray();
        }
    }
}
