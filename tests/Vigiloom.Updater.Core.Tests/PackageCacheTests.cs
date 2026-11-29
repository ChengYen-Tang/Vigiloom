using System.Net;
using System.Security.Cryptography;
using System.Text;
using Vigiloom.UpdateSecurity;
using Vigiloom.Updater.Core.Packages;

namespace Vigiloom.Updater.Core.Tests;

[TestClass]
public sealed class PackageCacheTests(TestContext context)
{
    [TestMethod]
    [DataRow("http")]
    [DataRow("https")]
    public async Task CacheReusesOnlyHashVerifiedPackage(string scheme)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "package-test-" + Guid.NewGuid().ToString("N"));
        var content = "package"u8.ToArray();
        var hash = Convert.ToHexStringLower(SHA256.HashData(content));
        var json = $$"""{"schema":1,"version":"1.2.3","rid":"win-x64","size":{{content.Length}},"sha256":"{{hash}}"}""";
        var manifest = PackageManifest.Parse(new VerifiedManifest(Encoding.UTF8.GetBytes(json)));
        try
        {
            using var handler = new PackageHandler(content);
            using var http = new HttpClient(handler);
            var downloader = new PackageArchiveDownloader(new Uri($"{scheme}://updates.example.test/"), http);
            var cache = new LocalPackageCache(directory, downloader, TimeProvider.System);
            await using (var first = await cache.OpenManifestAsync(manifest, context.CancellationToken)) Assert.AreEqual(content.Length, first.Length);
            await using (var second = await cache.OpenManifestAsync(manifest, context.CancellationToken)) Assert.AreEqual(content.Length, second.Length);
            Assert.AreEqual(1, handler.Requests);
            await File.WriteAllTextAsync(Path.Combine(directory, hash + ".pkg"), "tampered", context.CancellationToken);
            await using (var repaired = await cache.OpenManifestAsync(manifest, context.CancellationToken))
                Assert.AreEqual(content.Length, repaired.Length);
            Assert.AreEqual(2, handler.Requests);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class PackageHandler(byte[] content) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(content) });
        }
    }
}
