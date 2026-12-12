using System.Net;
using System.Net.Sockets;
using System.Text;
using Vigiloom.Security.Application.Vulnerabilities;
using Vigiloom.Security.Application.Intelligence;

namespace Vigiloom.Security.Tests.Vulnerabilities;

[TestClass]
public sealed class MsrcDocumentClientTests
{
    [TestMethod]
    public async Task Fetch_UsesFixedEndpointAndChecksRequestedMonth()
    {
        using Handler handler = new(MsrcCvrfReaderTests.Example);
        using HttpClient client = new(handler);
        MsrcDocumentClient upstream = new(client);
        (byte[] Artifact, MsrcDocument Document) result = await upstream.FetchAsync("2025-Nov", 10000, 100, CancellationToken.None);
        Assert.AreEqual("https://api.msrc.microsoft.com/cvrf/v3.0/cvrf/2025-Nov", handler.Uri?.AbsoluteUri);
        Assert.AreEqual("application/json", handler.Accept);
        Assert.AreEqual("2025-Nov", result.Document.Id);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => upstream.FetchAsync("2025-Oct", 10000, 100, CancellationToken.None));
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => upstream.FetchAsync("2025-Xxx", 10000, 100, CancellationToken.None));
    }

    [TestMethod]
    public async Task Fetch_RejectsOversizedOrEncodedResponses()
    {
        using Handler handler = new(MsrcCvrfReaderTests.Example);
        using HttpClient client = new(handler);
        MsrcDocumentClient upstream = new(client);
        await Assert.ThrowsAsync<InvalidDataException>(() => upstream.FetchAsync("2025-Nov", 10, 100, CancellationToken.None));
        handler.Encoded = true;
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => upstream.FetchAsync("2025-Nov", 10000, 100, CancellationToken.None));
    }

    [TestMethod]
    public async Task Fetch_ObservesCallerCancellation()
    {
        using Handler handler = new(MsrcCvrfReaderTests.Example);
        using HttpClient client = new(handler);
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => new MsrcDocumentClient(client).FetchAsync("2025-Nov", 10000, 100, cancellation.Token));
    }

    [TestMethod]
    public async Task Fetch_RejectsRedirectAndUsesNonRedirectingTransport()
    {
        using HttpClientHandler transport = (HttpClientHandler)IntelligenceHttp.CreateKevHandler();
        Assert.IsFalse(transport.AllowAutoRedirect);
        Assert.AreEqual(DecompressionMethods.None, transport.AutomaticDecompression);
        using Handler handler = new(MsrcCvrfReaderTests.Example) { Redirect = true };
        using HttpClient client = new(handler);
        await Assert.ThrowsAsync<HttpRequestException>(() => new MsrcDocumentClient(client).FetchAsync("2025-Nov", 10000, 100, CancellationToken.None));
    }

    [TestMethod]
    public async Task Transport_DoesNotFollowRealRedirect()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        Task server = Task.Run(async () =>
        {
            using TcpClient socket = await listener.AcceptTcpClientAsync(deadline.Token);
            await using NetworkStream stream = socket.GetStream();
            byte[] buffer = new byte[2048];
            Assert.IsGreaterThan(0, await stream.ReadAsync(buffer, deadline.Token));
            byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{port}/redirected\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(response, deadline.Token);
        }, deadline.Token);
        List<Exception> failures = new();
        try
        {
            using HttpClient client = new(IntelligenceHttp.CreateKevHandler());
            using HttpResponseMessage response = await client.GetAsync($"http://127.0.0.1:{port}/original", deadline.Token);
            Assert.AreEqual(HttpStatusCode.Redirect, response.StatusCode);
            await server;
            Assert.IsFalse(listener.Pending());
        }
        catch (Exception error) { failures.Add(error); }
        finally
        {
            try { await deadline.CancelAsync(); } catch (Exception error) { failures.Add(error); }
            try { listener.Stop(); } catch (Exception error) { failures.Add(error); }
            try { await server; } catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            catch (SocketException) when (deadline.IsCancellationRequested) { } catch (Exception error) { failures.Add(error); }
        }
        if (failures.Count != 0) throw new AggregateException(failures);
    }

    private sealed class Handler(string json) : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }
        public string? Accept { get; private set; }
        public bool Encoded { get; set; }
        public bool Redirect { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            Accept = request.Headers.Accept.Single().MediaType;
            HttpResponseMessage? response = new(Redirect ? HttpStatusCode.Redirect : HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(json)) };
            if (Redirect) response.Headers.Location = new Uri("https://example.invalid/");
            if (Encoded) response.Content.Headers.ContentEncoding.Add("gzip");
            return Task.FromResult(response);
        }
    }
}
