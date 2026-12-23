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
    public void WslSystemMountsDoNotCountAsDisksOrCollectionFailures()
    {
        MountCandidates result = VolumeReader.ParseMounts(
        [
            "1 0 8:80 / / rw,relatime - ext4 /dev/sdf rw",
            "2 1 0:30 / /mnt/wslg rw - tmpfs none rw",
            "3 2 8:80 / /mnt/wslg/distro ro,relatime shared:42 - ext4 /dev/sdf rw",
            "4 2 0:31 /usr/share/doc /mnt/wslg/doc rw - overlay none rw",
            "5 2 0:31 /etc/versions.txt /mnt/wslg/versions.txt rw - overlay none rw",
            "6 1 0:32 / /usr/lib/wsl/lib rw - overlay none rw",
            "7 1 0:33 / /usr/lib/modules/6.18-microsoft-standard-WSL2 rw - overlay none rw",
            "8 1 8:16 /6.18-microsoft-standard-WSL2/linux-headers /usr/src/linux-headers-6.18-microsoft-standard-WSL2 ro,relatime - ext4 /dev/sdb ro",
            "9 1 8:32 / /mnt/wslg-backup ro,relatime - ext4 /dev/sdc ro",
            "10 1 0:34 / /srv/data rw - overlay none rw"
        ]);

        Assert.AreSequenceEqual(["/", "/mnt/wslg-backup", "/srv/data"], result.Mounts);
        Assert.AreEqual(0, result.InvalidMounts);
    }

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
