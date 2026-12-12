using Vigiloom.Agent.Platforms.Linux.Metrics;

namespace Vigiloom.Agent.Tests.Metrics;

[TestClass]
public sealed class LinuxMetricParsingTests
{
    [TestMethod]
    public void DiskstatsReadsMixedWhitespaceAndOnlyUsesKnownColumns()
    {
        DiskSnapshot? result = DiskReader.Parse([" 8 \t0\u2003sda 1 2 3 4 5 6 7 8 9 10 11 12 13 \t"]);

        Assert.IsNotNull(result);
        Assert.HasCount(1, result.Devices);
        Assert.AreEqual(new DiskCounters(1, 3, 4, 5, 7, 8), result.Devices["8:0:sda"]);
        Assert.IsFalse(result.Truncated);
    }

    [TestMethod]
    [DataRow("8 0 sda 1 2 3 4 5 6 7 8 9 10")]
    [DataRow("8 0 sd\u0001a 1 2 3 4 5 6 7 8 9 10 11")]
    public void DiskstatsRejectsIncompleteRowsAndControlCharacters(string line) =>
        Assert.IsNull(DiskReader.Parse([line]));

    [TestMethod]
    public void MountInfoDecodesEscapesAndExcludesCoveredLocalMounts()
    {
        MountCandidates result = VolumeReader.ParseMounts(
        [
            @"1 0 8:1 /  /srv\040disk\134name rw optional:1 - ext4 /dev/sda1 rw",
            "2 0 0:1 / /remote rw - nfs share rw",
            "3 0 8:2 / /remote/local rw - ext4 /dev/sda2 rw",
            "4 0 8:3 / /remote-other rw - ext4 /dev/sda3 rw"
        ]);

        Assert.AreSequenceEqual([@"/srv disk\name", "/remote-other"], result.Mounts);
        Assert.AreEqual(1, result.InvalidMounts);
        Assert.IsFalse(result.Malformed);
    }
}
