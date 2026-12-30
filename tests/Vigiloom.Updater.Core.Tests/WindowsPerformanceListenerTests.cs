using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.Principal;
using Vigiloom.BuildingBlocks.Transport;
using Vigiloom.BuildingBlocks.Windows.Metrics;
using Vigiloom.Updater.Core.Transport;

namespace Vigiloom.Updater.Core.Tests;

[TestClass]
[OSCondition(OperatingSystems.Windows)]
[SupportedOSPlatform("windows")]
public sealed class WindowsPerformanceListenerTests(TestContext context)
{
    [TestMethod]
    public async Task FixedCountersSurviveDisconnectAndRejectInvalidIntervals()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(30));
        string name = $"Vigiloom.Tests.Performance.{Guid.CreateVersion7():N}";
        Task listener = WindowsInventoryListener.ListenPerformanceAsync(identity.User!, name, stop.Token);
        try
        {
            await using (NamedPipeClientStream abandoned = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
                await abandoned.ConnectAsync(stop.Token);
            await Assert.ThrowsAsync<IOException>(() => SampleAsync(TimeSpan.Zero));
            await Assert.ThrowsAsync<IOException>(() => SampleAsync(TimeSpan.FromHours(3)));
            PerformanceSample first = await SampleAsync(TimeSpan.FromSeconds(60));
            Assert.IsNull(first.Cpu?.Total);
            Assert.AreEqual(0, first.Disk?.Disks.Count ?? 0);
            await Task.Delay(250, stop.Token);
            PerformanceSample next = await SampleAsync(TimeSpan.FromSeconds(60));
            if (first.Cpu is { Incomplete: false })
            {
                Assert.IsNotNull(next.Cpu);
                Assert.IsNotEmpty(next.Cpu.Cores);
                Assert.IsTrue(next.Cpu.Total is >= 0 and <= 100);
            }
            if (first.Disk is { Incomplete: false })
            {
                Assert.IsNotNull(next.Disk);
                Assert.IsNotEmpty(next.Disk.Disks);
            }
            PerformanceSample reset = await SampleAsync(TimeSpan.FromTicks(1));
            Assert.IsNull(reset.Cpu?.Total);
            Assert.AreEqual(0, reset.Disk?.Disks.Count ?? 0);
        }
        finally
        {
            await stop.CancelAsync();
            try { await listener; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        async Task<PerformanceSample> SampleAsync(TimeSpan interval)
        {
            await using NamedPipeClientStream pipe = new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(stop.Token);
            await BoundedJsonFrame.WriteAsync(pipe, interval, stop.Token);
            PerformanceSample result = await BoundedJsonFrame.ReadAsync<PerformanceSample>(pipe, stop.Token, PerformanceSample.MaximumBytes);
            await pipe.WriteAsync(new byte[] { 1 }, stop.Token);
            return result;
        }
    }
}
