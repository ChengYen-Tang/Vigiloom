extern alias AgentHarness;
using System.Diagnostics;
using System.Text.Json;
using Vigiloom.Agent.Core.Processes;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class ProcessInstanceReplayTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task ProcessIdentity_RemainsStableAcrossIndependentAgentProcesses()
    {
        ProcessObservation first = await ObserveAsync(Environment.ProcessId, TestContext.CancellationToken);
        ProcessObservation second = await ObserveAsync(Environment.ProcessId, TestContext.CancellationToken);
        Assert.AreEqual(first.ProcessId, second.ProcessId);
        Assert.AreEqual(first.StableKey, second.StableKey);
    }

    private static async Task<ProcessObservation> ObserveAsync(int pid, CancellationToken token)
    {
        ProcessStartInfo start = new("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(typeof(AgentHarness::AgentHostHarnessMarker).Assembly.Location);
        start.ArgumentList.Add("--observe-process-pid");
        start.ArgumentList.Add(pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Agent probe.");
        Task<string> output = process.StandardOutput.ReadToEndAsync(token);
        Task<string> error = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token);
            string text = await output;
            string diagnostics = await error;
            Assert.AreEqual(0, process.ExitCode, diagnostics);
            return JsonSerializer.Deserialize<ProcessObservation>(text) ?? throw new InvalidDataException("Probe returned no observation.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(cleanup.Token);
            }
        }
    }
}
