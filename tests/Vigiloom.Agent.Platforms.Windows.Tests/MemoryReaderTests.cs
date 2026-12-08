using System.Runtime.Versioning;
using Vigiloom.Agent.Platforms.Windows.Metrics;

namespace Vigiloom.Agent.Platforms.Windows.Tests;

[TestClass]
public sealed class MemoryReaderTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void Read_OnWindowsReturnsPhysicalMemory()
    {
        MemorySnapshot result = MemoryReader.Read();
        Assert.IsGreaterThan(0UL, result.TotalBytes);
        Assert.IsLessThanOrEqualTo(result.TotalBytes, result.AvailableBytes);
    }
}
