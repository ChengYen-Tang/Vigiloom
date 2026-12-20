using System.Text;
using Vigiloom.Agent.Core.Security;
using Vigiloom.Contracts.Agent.Integrity;

namespace Vigiloom.Agent.Core.Tests;

[TestClass]
public sealed class YaraTargetsTests(TestContext context)
{
    [TestMethod]
    public async Task ScanListUsesNativeEncodingWithoutBomAndSkipsMissingFiles()
    {
        CancellationToken token = context.CancellationToken;
        const string name = "異動 file.txt";
        string root = Path.Combine(AppContext.BaseDirectory, $"yara-{Guid.CreateVersion7():N}");
        string path = Path.Combine(root, name);
        string manifest = Path.Combine(root, "scan.list");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(path, "demo", token);
            string[] keys = [IntegrityKey.Create(IntegrityItemKind.File, [name]), IntegrityKey.Create(IntegrityItemKind.File, ["missing"])];
            (long bytes, int skipped) = await YaraTargets.WriteAsync(root, keys, 128, manifest, token);
            Assert.AreEqual(4L, bytes);
            Assert.AreEqual(1, skipped);
            Encoding encoding = OperatingSystem.IsWindows() ? Encoding.Unicode : Encoding.UTF8;
            Assert.AreSequenceEqual(encoding.GetBytes(path + "\n"), await File.ReadAllBytesAsync(manifest, token));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
