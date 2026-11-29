using Vigiloom.Agent.Platforms.Windows.Integrity;
using Vigiloom.Contracts.Agent.Integrity;

namespace Vigiloom.Agent.Platforms.Windows.Tests;

[TestClass]
public sealed class FileScopeReaderTests(TestContext context)
{
    [TestMethod]
    public async Task ScansFileChangesAndHonorsExclusions()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Requires Windows."); return; }
        var directory = Path.Combine(AppContext.BaseDirectory, "integrity-test-" + Guid.CreateVersion7().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "observed.txt"), "before", context.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(directory, "ignored.txt"), "excluded", context.CancellationToken);
            var scope = new IntegrityScope(Guid.CreateVersion7(), 1, IntegrityScopeKind.Directory, directory, true,
                ["ignored.txt"], 60, 100, 1024, 10240, 4);
            var before = await FileScopeReader.ReadAsync(scope, context.CancellationToken);
            Assert.AreEqual(IntegrityScanOutcome.Complete, before.Outcome);
            var key = IntegrityKey.Create(IntegrityItemKind.File, ["observed.txt"]);
            var initial = before.Items.Single(item => item.Key == key);
            Assert.IsFalse(before.Items.Any(item => item.Key.Contains("ignored.txt", StringComparison.OrdinalIgnoreCase)));
            await File.WriteAllTextAsync(Path.Combine(directory, "observed.txt"), "after", context.CancellationToken);
            var after = await FileScopeReader.ReadAsync(scope, context.CancellationToken);
            Assert.AreEqual(IntegrityScanOutcome.Complete, after.Outcome);
            Assert.AreNotEqual(initial.ContentDigest, after.Items.Single(item => item.Key == key).ContentDigest);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
