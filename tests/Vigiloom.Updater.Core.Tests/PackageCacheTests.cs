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
        string directory = Path.Combine(AppContext.BaseDirectory, "package-test-" + Guid.NewGuid().ToString("N"));
        byte[] content = "package"u8.ToArray();
        string hash = Convert.ToHexStringLower(SHA256.HashData(content));
        string json = $$"""{"schema":1,"version":"1.2.3","rid":"win-x64","size":{{content.Length}},"sha256":"{{hash}}"}""";
        PackageManifest manifest = PackageManifest.Parse(new VerifiedManifest(Encoding.UTF8.GetBytes(json)));
        try
        {
            using PackageHandler handler = new(content);
            using HttpClient http = new(handler);
            PackageArchiveDownloader downloader = new(new Uri($"{scheme}://updates.example.test/"), http);
            LocalPackageCache cache = new(directory, downloader, TimeProvider.System);
            await using (Stream first = await cache.OpenManifestAsync(manifest, context.CancellationToken)) Assert.AreEqual(content.Length, first.Length);
            await using (Stream second = await cache.OpenManifestAsync(manifest, context.CancellationToken)) Assert.AreEqual(content.Length, second.Length);
            Assert.AreEqual(1, handler.Requests);
            await File.WriteAllTextAsync(Path.Combine(directory, hash + ".pkg"), "tampered", context.CancellationToken);
            await using (Stream repaired = await cache.OpenManifestAsync(manifest, context.CancellationToken))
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
