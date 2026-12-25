using System.Diagnostics;
using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Processes;
using Vigiloom.Agent.Platforms.Windows.Processes;

namespace Vigiloom.Agent.Platforms.Windows.Tests;

[TestClass]
public sealed class ProcessIdentityTests
{
    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public void ConcurrentReadsOnlyIncludeTheExecutableWhenRequested()
    {
        using Process current = Process.GetCurrentProcess();
        ProcessObservation observation = new(current.Id, current.StartTime.ToUniversalTime(), current.ProcessName, "self");
        string? executable = Environment.ProcessPath;
        Assert.IsNotNull(executable);
        Parallel.For(0, 32, index =>
        {
            bool include = index % 2 == 0;
            ProcessIdentityReader.Details details = ProcessIdentityReader.Read(observation, include);
            Assert.AreEqual(include ? executable : null, details.ExecutablePath);
        });
    }
}
