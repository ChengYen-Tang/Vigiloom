namespace Vigiloom.Web.Tests.Fixtures;

/// <summary>Simulate a failed read without waiting for DNS or TCP retries on the test machine.</summary>
internal sealed class OfflineDependency(HttpMethod method) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Assert.AreEqual(method, request.Method);
        throw new HttpRequestException(HttpRequestError.ConnectionError, "Test dependency is offline.");
    }
}
