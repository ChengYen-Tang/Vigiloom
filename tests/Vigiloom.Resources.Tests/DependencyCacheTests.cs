using Microsoft.Extensions.Configuration;
using Vigiloom.Resources.AgentPackages;

namespace Vigiloom.Resources.Tests;

[TestClass]
public sealed class DependencyCacheTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task OnlyKnownAssetsAreFetchedAndConcurrentRequestsShareOneDownload()
    {
        using Source source = new();
        CancellationToken token = TestContext.CancellationToken;
        DependencyCache cache = source.CreateCache();
        Assert.IsNull(await cache.GetAsync("../vc-x64.exe", token));
        Assert.IsNull(await cache.GetAsync("https://example.com/", token));
        string?[] paths = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => cache.GetAsync("vc-x64.exe", token)));
        Assert.HasCount(1, paths.Distinct());
        Assert.IsTrue(File.Exists(paths[0]));
        Assert.AreEqual(paths[0], await source.CreateCache().GetAsync("vc-x64.exe", token));
        Assert.AreEqual(1, source.Count);
    }

    [TestMethod]
    public async Task FailedVerificationLeavesNoPartialFile()
    {
        using Source source = new();
        CancellationToken token = TestContext.CancellationToken;
        DependencyCache cache = source.CreateCache();
        foreach (string name in new[] { "yara64.zip", "sysmon.zip" })
            await Assert.ThrowsExactlyAsync<InvalidDataException>(() => cache.GetAsync(name, token));
        Assert.IsEmpty(Directory.GetFiles(source.Root, "*", SearchOption.AllDirectories));
    }

    private sealed class Source : HttpMessageHandler, IHttpClientFactory
    {
        public string Root { get; } = Directory.CreateTempSubdirectory().FullName;
        public int Count;
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        public DependencyCache CreateCache() => new(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Vigiloom:AgentPackages:CachePath"] = Root }).Build(), this, Microsoft.Extensions.Logging.Abstractions.NullLogger<DependencyCache>.Instance);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            Assert.IsNull(request.Headers.Authorization);
            await Task.Yield();
            return new HttpResponseMessage { RequestMessage = request, Content = new ByteArrayContent("MZ"u8.ToArray()) };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Directory.Exists(Root)) Directory.Delete(Root, true);
            base.Dispose(disposing);
        }
    }
}
