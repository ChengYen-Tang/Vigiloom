using System.Net;
using System.Net.Sockets;
using System.IO.Compression;
using System.Text;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Application.Vulnerabilities;

namespace Vigiloom.Security.Tests.Vulnerabilities;

[TestClass]
public sealed class DebianTrackerClientTests(TestContext context)
{
    [TestMethod]
    public async Task Fetch_UsesOfficialEndpointAndPreservesBytes()
    {
        Handler handler = new(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("{}"u8.ToArray()) });
        using HttpClient client = new(handler);
        byte[] result = await new DebianTrackerClient(client).FetchAsync(1024, CancellationToken.None);
        CollectionAssert.AreEqual("{}"u8.ToArray(), result);
        Assert.AreEqual("https://security-tracker.debian.org/tracker/data/json", handler.RequestUri);
        Assert.AreEqual("gzip", handler.Encoding);
    }

    [TestMethod]
    public async Task Fetch_RejectsGzipThatExpandsPastLimit()
    {
        using MemoryStream compressed = new();
        await using (GZipStream gzip = new(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            await gzip.WriteAsync(new byte[2048], context.CancellationToken);
        byte[] payload = compressed.ToArray();
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = Task.Run(async () =>
        {
            using TcpClient connection = await listener.AcceptTcpClientAsync(context.CancellationToken);
            await using NetworkStream stream = connection.GetStream();
            byte[] request = new byte[4096];
            await stream.ReadAtLeastAsync(request, 1, cancellationToken: context.CancellationToken);
            byte[] header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header, context.CancellationToken);
            await stream.WriteAsync(payload, context.CancellationToken);
        }, context.CancellationToken);
        using HttpClient client = new(IntelligenceHttp.CreateDebianHandler());
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new VendorSnapshotClient(client, new Uri($"http://127.0.0.1:{port}/"), compressed: true)
            .FetchAsync(1024, context.CancellationToken));
        await server;
    }

    [TestMethod]
    public async Task Fetch_RejectsOversizeRedirectAndUnexpectedEncoding()
    {
        using HttpClient oversized = new(new Handler(() => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1025]) }));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new DebianTrackerClient(oversized).FetchAsync(1024, CancellationToken.None));
        using HttpClient redirect = new(new Handler(() => new HttpResponseMessage(HttpStatusCode.Found)));
        await Assert.ThrowsAsync<HttpRequestException>(() => new DebianTrackerClient(redirect).FetchAsync(1024, CancellationToken.None));
        using HttpClient encoded = new(new Handler(() =>
        {
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new ByteArrayContent("{}"u8.ToArray()) };
            response.Content.Headers.ContentEncoding.Add("gzip");
            return response;
        }));
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => new DebianTrackerClient(encoded).FetchAsync(1024, CancellationToken.None));
    }

    private sealed class Handler(Func<HttpResponseMessage> response) : HttpMessageHandler
    {
        public string? RequestUri { get; private set; }
        public string? Encoding { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            RequestUri = request.RequestUri?.AbsoluteUri;
            Encoding = request.Headers.AcceptEncoding.ToString();
            return Task.FromResult(response());
        }
    }
}
