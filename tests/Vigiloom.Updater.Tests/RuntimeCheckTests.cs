using System.Diagnostics;

namespace Vigiloom.Updater.Tests;

[TestClass]
public sealed class RuntimeCheckTests(TestContext testContext)
{
    [TestMethod]
    [Timeout(30000, CooperativeCancellation = true)]
    public async Task CheckRuntime_ExitsWithoutStartingUpdaterHost()
    {
        ProcessStartInfo? start = new("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Vigiloom.Updater.dll"));
        start.ArgumentList.Add("check-runtime");
        start.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "0";
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start Updater.");
        try
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync(testContext.CancellationToken);
            Task<string> errors = process.StandardError.ReadToEndAsync(testContext.CancellationToken);
            await process.WaitForExitAsync(testContext.CancellationToken);
            Assert.AreEqual(0, process.ExitCode, await errors);
            Assert.Contains("Updater runtime check passed.", await output);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            using CancellationTokenSource cleanupTimeout = new(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(cleanupTimeout.Token);
        }
    }
}
