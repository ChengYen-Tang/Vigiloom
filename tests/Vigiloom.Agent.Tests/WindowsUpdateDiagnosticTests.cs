using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Hosting.Inventory;
using Vigiloom.BuildingBlocks.Transport;
using Vigiloom.BuildingBlocks.Windows;

namespace Vigiloom.Agent.Tests;

[TestClass]
[OSCondition(OperatingSystems.Windows)]
[SupportedOSPlatform("windows")]
public sealed class WindowsUpdateDiagnosticTests(TestContext context)
{
    [TestMethod]
    public void OnlyTheFinalFailedReadEmitsAnAgentWarning()
    {
        List<WindowsUpdateFailure> warnings = [];
        InventoryCollector collector = new(TimeProvider.System, warnings.Add);
        WindowsUpdateFailure failure = new("UpdaterConnect", "TimeoutException", 2001);
        Assert.AreEqual(InventoryReadStatus.Partial, collector.WindowsUpdates(new(WindowsScanStatus.Partial, [])).Status);
        Assert.IsEmpty(warnings);
        Assert.AreEqual(InventoryReadStatus.PermissionDenied,
            collector.WindowsUpdates(new(WindowsScanStatus.PermissionDenied, []) { Failure = failure }).Status);
        Assert.AreSame(failure, warnings.Single());
        Assert.Contains("ElapsedMs=2001", failure.ToString());
    }

    [TestMethod]
    [DataRow("80070005", WindowsScanStatus.PermissionDenied)]
    [DataRow("8024001E", WindowsScanStatus.Error)]
    public async Task ReportsStageAndCodeWithoutExceptionText(string code, WindowsScanStatus expected)
    {
        using SemaphoreSlim gate = new(1, 1);
        WindowsUpdateScan scan = await WindowsUpdateReader.RunBoundedAsync((attempt, _) =>
        {
            attempt.Stage = "EndSearch";
            throw new COMException("sensitive content", Convert.ToInt32(code, 16));
        }, TimeSpan.FromSeconds(5), gate, context.CancellationToken);

        Assert.AreEqual(expected, scan.Status);
        Assert.IsNotNull(scan.Failure);
        Assert.AreEqual("EndSearch", scan.Failure.Stage);
        Assert.Contains($"HRESULT=0x{code}", scan.Failure.ToString());
        Assert.DoesNotContain("sensitive content", scan.Failure.ToString());
    }

    [TestMethod]
    public async Task DistinguishesBusyReaderFromActiveSearchTimeout()
    {
        using SemaphoreSlim gate = new(1, 1);
        TaskCompletionSource<WindowsUpdateScan> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            WindowsUpdateScan active = await WindowsUpdateReader.RunBoundedAsync((attempt, _) =>
            {
                attempt.Stage = "WaitForSearch";
                return pending.Task;
            }, TimeSpan.FromMilliseconds(500), gate, context.CancellationToken);
            Assert.AreEqual("WaitForSearch", active.Failure?.Stage);
            Assert.AreEqual("Timeout", active.Failure?.Reason);
            Assert.IsTrue(active.Failure?.ElapsedMs > 0);
            WindowsUpdateScan busy = await WindowsUpdateReader.RunBoundedAsync((_, _) => throw new AssertFailedException(),
                TimeSpan.Zero, gate, context.CancellationToken);
            Assert.AreEqual("WaitForPreviousSearch", busy.Failure?.Stage);
        }
        finally
        {
            pending.TrySetResult(new(WindowsScanStatus.Partial, []));
            Assert.IsTrue(await gate.WaitAsync(TimeSpan.FromSeconds(5), context.CancellationToken));
        }
    }

    [TestMethod]
    public async Task CallerCancellationIsNotReportedAsInventoryFailure()
    {
        using SemaphoreSlim gate = new(1, 1);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        await Assert.ThrowsAsync<OperationCanceledException>(() => WindowsUpdateReader.RunBoundedAsync((_, ct) =>
        {
            stop.Cancel();
            return Task.FromCanceled<WindowsUpdateScan>(ct);
        }, TimeSpan.FromSeconds(5), gate, stop.Token));
        Assert.IsTrue(await gate.WaitAsync(TimeSpan.FromSeconds(5), context.CancellationToken));
    }

    [TestMethod]
    public async Task ResultCodesAreLocalOnlyAndOldPipeFramesRemainReadable()
    {
        WindowsUpdateReader.Attempt attempt = new() { Stage = "EndSearch" };
        WindowsUpdateScan failed = attempt.Fail("SearchResult", resultCode: 4);
        Assert.Contains("ResultCode=4", failed.Failure!.ToString());
        using MemoryStream stream = new();
        await BoundedJsonFrame.WriteAsync(stream, failed, context.CancellationToken);
        using JsonDocument frame = JsonDocument.Parse(stream.ToArray().AsMemory(sizeof(int)));
        Assert.AreSequenceEqual(new[] { "items", "status" }, frame.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        stream.Position = 0;
        WindowsUpdateScan result = await BoundedJsonFrame.ReadAsync<WindowsUpdateScan>(stream, context.CancellationToken);
        Assert.AreEqual(WindowsScanStatus.Error, result.Status);
        Assert.IsNull(result.Failure);
    }
}
