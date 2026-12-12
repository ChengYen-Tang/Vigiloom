using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Vigiloom.Security.Application.Vulnerabilities;

namespace Vigiloom.Security.Tests.Vulnerabilities;

[TestClass]
public sealed class UbuntuOsvDocumentTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task Create_PreservesBytesAndDeduplicatesOnlyIdenticalPackageScopes()
    {
        byte[] raw = Encoding.UTF8.GetBytes("""
            {"id":"UBUNTU-CVE-2025-0012","modified":"2025-01-01T00:00:00Z","affected":[
              {"package":{"ecosystem":"Ubuntu:24.04:LTS","name":"openssl"}},
              {"package":{"ecosystem":"Ubuntu:24.04:LTS","name":"openssl"}},
              {"package":{"ecosystem":"Ubuntu:22.04","name":"openssl"}}]}
            """);
        UbuntuOsvRecord record = UbuntuOsvReader.Read(raw, 1024);
        UbuntuOsvDocument document = await UbuntuOsvDocument.CreateAsync(record, raw, TestContext.CancellationToken);

        Assert.AreSequenceEqual(SHA256.HashData(raw), document.Digest);
        Assert.AreEqual(raw.Length, document.OriginalLength);
        Assert.HasCount(2, document.Scopes);
        Assert.Contains(new UbuntuPackageScope("Ubuntu:24.04:LTS", "openssl"), document.Scopes);
        Assert.Contains(new UbuntuPackageScope("Ubuntu:22.04", "openssl"), document.Scopes);
        using BrotliStream input = new(new MemoryStream(document.Compressed), CompressionMode.Decompress);
        using MemoryStream restored = new();
        await input.CopyToAsync(restored, TestContext.CancellationToken);
        Assert.AreSequenceEqual(raw, restored.ToArray());
    }
}
