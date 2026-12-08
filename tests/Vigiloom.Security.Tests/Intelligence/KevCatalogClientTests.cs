using System.Net;
using System.Security.Cryptography;
using System.Text;
using Vigiloom.Security.Application.Intelligence;

namespace Vigiloom.Security.Tests.Intelligence;

[TestClass]
public sealed class KevCatalogClientTests
{
    [TestMethod]
    public async Task FetchAsync_UsesOfficialFeedAndHashesContent()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("example");
        using HttpClient http = new(new Handler(request =>
        {
            Assert.AreEqual("www.cisa.gov", request.RequestUri!.Host);
            Assert.IsTrue(request.Headers.IfNoneMatch.Any());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        KevDownload result = await new KevCatalogClient(http).FetchAsync("\"version\"", null, bytes.Length, CancellationToken.None);
        CollectionAssert.AreEqual(bytes, result.Content);
        CollectionAssert.AreEqual(SHA256.HashData(bytes), result.Digest);
    }

    [TestMethod]
    public async Task FetchAsync_RejectsUnconditional304AndOversizeResponse()
    {
        using HttpClient notModified = new(new Handler(_ => new HttpResponseMessage(HttpStatusCode.NotModified)));
        await Assert.ThrowsAsync<InvalidDataException>(() => new KevCatalogClient(notModified).FetchAsync(null, null, 10, CancellationToken.None));
        KevDownload result = await new KevCatalogClient(notModified).FetchAsync("\"version\"", null, 10, CancellationToken.None);
        Assert.IsNull(result.Content);
        using HttpClient oversized = new(new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[11]) }));
        await Assert.ThrowsAsync<InvalidDataException>(() => new KevCatalogClient(oversized).FetchAsync(null, null, 10, CancellationToken.None));
    }

    [TestMethod]
    public async Task FetchAsync_RejectsRedirectsAndEncodedResponses()
    {
        using HttpClientHandler transport = (HttpClientHandler)IntelligenceHttp.CreateKevHandler();
        Assert.IsFalse(transport.AllowAutoRedirect);
        Assert.AreEqual(DecompressionMethods.None, transport.AutomaticDecompression);
        using HttpClient redirect = new(new Handler(_ => new HttpResponseMessage(HttpStatusCode.Redirect)));
        await Assert.ThrowsAsync<HttpRequestException>(() => new KevCatalogClient(redirect).FetchAsync(null, null, 10, CancellationToken.None));
        using HttpClient encoded = new(new Handler(_ =>
        {
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
            response.Content.Headers.ContentEncoding.Add("gzip");
            return response;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => new KevCatalogClient(encoded).FetchAsync(null, null, 10, CancellationToken.None));
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(send(request));
    }
}
