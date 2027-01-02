using Microsoft.Extensions.Time.Testing;
using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Agent.Core.Processes;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Agent.Hosting.Inventory;
using Vigiloom.Agent.Hosting.Metrics;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Tests;

[TestClass]
public sealed class ProcessInventoryTests(TestContext context)
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FirstProcessSampleStaysDueUntilThisOwnerNegotiates(bool supported)
    {
        FakeTimeProvider clock = new();
        IdentityVault vault = new(Path.Combine(AppContext.BaseDirectory, $"metrics-{Guid.CreateVersion7():N}"));
        AgentSettingsOwner owner = new(Guid.CreateVersion7(), "https://localhost/", vault.StateDirectory);
        ProcessSamples samples = new(clock);
        samples.SetSupport(owner with { AgentId = Guid.CreateVersion7() }, !supported);
        CountingCollector collector = new();
        using MetricSamplingCycle cycle = new(owner, new DurableBatchQueue(vault, owner.AgentId), clock, collector, samples);
        Task<MetricCycleResult> Poll() => cycle.RunAsync(AgentMetricSettings.Default, context.CancellationToken);
        await Poll();
        Assert.AreEqual(1, collector.HostCalls);
        Assert.AreEqual(0, collector.ProcessCalls);
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.IsFalse((await Poll()).Sampled);
        samples.SetSupport(owner, supported);
        await Poll();
        Assert.AreEqual(1, collector.ProcessCalls);
        Assert.AreEqual(1, collector.HostCalls);
        Assert.AreEqual(supported, samples.Capture(owner, clock.GetUtcNow(), []));
        Assert.IsFalse((await Poll()).Sampled);
    }

    private sealed class CountingCollector : IHostMetricCollector
    {
        public int HostCalls { get; private set; }
        public int ProcessCalls { get; private set; }

        public Task<HostMetricCollection> CollectAsync(TimeSpan maximumInterval, CancellationToken token, bool includeProcesses = true)
        {
            Assert.IsFalse(includeProcesses);
            HostCalls++;
            return Task.FromResult(new HostMetricCollection([], []));
        }

        public HostMetricCollection CollectProcesses(TimeSpan maximumInterval, CancellationToken token, TimeSpan? collectionBudget = null)
        {
            ProcessCalls++;
            return new([], []);
        }

        public void Dispose() { }
    }

    [TestMethod]
    public void SnapshotIsScopedToOwnerProcessLifetimeAndSamplingWindow()
    {
        FakeTimeProvider clock = new();
        DateTimeOffset now = clock.GetUtcNow();
        AgentSettingsOwner owner = new(Guid.CreateVersion7(), "https://localhost/", "test");
        ProcessSamples samples = new(clock);
        TimeSpan limit = TimeSpan.FromMinutes(2);
        samples.SetSupport(owner, true);
        Assert.IsTrue(samples.Capture(owner, now, [new(new(10, 20, TimeSpan.Zero, 123), null, null, 0)]));
        samples.SetSupport(owner, true);
        Assert.IsNull(samples.Read(owner with { AgentId = Guid.CreateVersion7() }, limit));
        IReadOnlyDictionary<(int, long), ProcessUsage> read = samples.Read(owner, limit)!;
        Assert.IsFalse(read.ContainsKey((10, 21)));
        Assert.AreEqual(new ProcessUsage(now, 123, null, null, 0), read[(10, 20)]);
        clock.Advance(limit + TimeSpan.FromSeconds(1));
        Assert.IsNull(samples.Read(owner, limit));
        samples.SetSupport(owner, false);
        Assert.IsFalse(samples.Capture(owner, clock.GetUtcNow(), []));
        samples.SetSupport(owner, true);
        Assert.IsTrue(samples.Capture(owner, clock.GetUtcNow(), []));
        Assert.IsEmpty(samples.Read(owner, limit)!);
    }

    [TestMethod]
    public void InventoryDisabledSuppressesProcessMetricsAndLegacyServerUsesMetricBatches()
    {
        TimeProvider clock = TimeProvider.System;
        AgentSettingsOwner owner = new(Guid.CreateVersion7(), "https://localhost/", "test");
        ProcessSamples samples = new(clock);
        bool inventory = false;
        samples.SetSupport(owner, true);
        using HostMetricCollector metrics = new(clock, (at, rates) => samples.Capture(owner, at, rates), () => inventory);
        HostMetricCollection Collect() => metrics.CollectProcesses(TimeSpan.FromMinutes(2), context.CancellationToken, TimeSpan.FromSeconds(20));
        Assert.IsEmpty(Collect().Points);
        Assert.IsEmpty(samples.Read(owner, TimeSpan.FromMinutes(2))!);
        inventory = true;
        samples.SetSupport(owner, false);
        Assert.Contains(point => point.Kind == AgentMetricKind.ProcessWorkingSetBytes, Collect().Points);
        Assert.IsNull(samples.Read(owner, TimeSpan.FromMinutes(2)));
        samples.SetSupport(owner, true);
        Assert.IsEmpty(Collect().Points);
        Assert.IsNotNull(samples.Read(owner, TimeSpan.FromMinutes(2)));
        AgentSettingsOwner nextOwner = owner with { AgentId = Guid.CreateVersion7() };
        samples.SetSupport(nextOwner, true);
        Assert.IsEmpty(Collect().Points);
        Assert.IsNull(samples.Read(owner, TimeSpan.FromMinutes(2)));
        Assert.IsNull(samples.Read(nextOwner, TimeSpan.FromMinutes(2)));
    }

    [TestMethod]
    public void ListenerOwnerIsCheckedOnceAndReusedOrUnavailablePidsStayUnlinked()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        InventoryReadResult<ListenerObservation> sockets = new(InventoryReadStatus.Complete,
            [new("tcp", "::", 1, 42), new("udp", "::", 1, 42), new("tcp", "::", 2, 43), new("tcp", "::", 3, null)]);
        int reads = 0;
        InventoryReadResult<InventoryEntry> result = ListenerOwners.Map(sockets, now, context.CancellationToken,
            pid => { reads++; return pid == 42 ? now.AddSeconds(-5) : now.AddSeconds(1); });
        Assert.AreEqual(2, reads);
        Assert.AreEqual(InventoryReadStatus.Partial, result.Status);
        Assert.AreEqual(now.AddSeconds(-5), result.Items[0].OwningProcessStartedAt);
        Assert.AreEqual(now.AddSeconds(-5), result.Items[1].OwningProcessStartedAt);
        Assert.IsNull(result.Items[2].OwningProcessStartedAt);
        Assert.IsNull(result.Items[3].OwningProcessStartedAt);
    }

    [TestMethod]
    public async Task LocalProcessSampleAndListenerShareInventoryIdentity()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) Assert.Inconclusive("Requires Windows or Linux.");
        TimeProvider clock = TimeProvider.System;
        AgentSettingsOwner owner = new(Guid.CreateVersion7(), "https://localhost/", "test");
        ProcessSamples samples = new(clock);
        samples.SetSupport(owner, true);
        using HostMetricCollector metrics = new(clock, (at, rates) => samples.Capture(owner, at, rates));
        TimeSpan interval = TimeSpan.FromMinutes(2);
        HostMetricCollection collected = metrics.CollectProcesses(interval, context.CancellationToken, TimeSpan.FromSeconds(20));
        Assert.IsEmpty(collected.Points);
        InventoryCollector collector = new(clock);
        InventoryReadResult<InventoryEntry> result = await collector.ReadAsync(InventorySource.HostProcesses,
            context.CancellationToken, samples.Read(owner, interval));
        InventoryEntry self = result.Items.Single(item => item.NumericId == Environment.ProcessId);
        Assert.IsNotNull(self.Usage);
        Assert.IsGreaterThan(0L, self.Usage.WorkingSetBytes);
        Assert.IsNull(self.Usage.CpuPercent);
        Assert.IsNull(self.Usage.DiskReadBytesPerSecond);
        Assert.IsNull(self.Usage.DiskWriteBytesPerSecond);
        metrics.CollectProcesses(interval, context.CancellationToken, TimeSpan.FromSeconds(20));
        ProcessUsage next = samples.Read(owner, interval)![(Environment.ProcessId, self.ProcessStartedAt!.Value.UtcTicks)];
        Assert.IsNotNull(next.CpuPercent);
        if (OperatingSystem.IsLinux() && File.Exists("/proc/self/io"))
        {
            Assert.IsNotNull(next.DiskReadBytesPerSecond);
            Assert.IsNotNull(next.DiskWriteBytesPerSecond);
        }
        else
        {
            Assert.IsNull(next.DiskReadBytesPerSecond);
            Assert.IsNull(next.DiskWriteBytesPerSecond);
        }
        using System.Net.Sockets.TcpListener socket = new(System.Net.IPAddress.Loopback, 0);
        socket.Start();
        int port = ((System.Net.IPEndPoint)socket.LocalEndpoint).Port;
        InventoryReadResult<InventoryEntry> listeners = await collector.ReadAsync(InventorySource.HostListeners, context.CancellationToken);
        InventoryEntry? endpoint = listeners.Items.FirstOrDefault(item => item.Protocol == "tcp" && item.Port == port &&
            item.OwningProcessId == Environment.ProcessId);
        if (OperatingSystem.IsLinux() && !File.Exists("/usr/bin/ss") && !File.Exists(Path.Combine(AppContext.BaseDirectory, "tools", "ss")))
            Assert.AreEqual(InventoryReadStatus.Partial, listeners.Status);
        else
        {
            Assert.IsNotNull(endpoint);
            Assert.AreEqual(self.ProcessStartedAt, endpoint.OwningProcessStartedAt);
        }
        DateTimeOffset now = clock.GetUtcNow();
        Assert.IsNotEmpty(InventoryChunkBuilder.Build(Guid.CreateVersion7(), 1, InventorySource.HostProcesses,
            now, now, (InventoryOutcome)result.Status, result.Items, result.PartialReason));
    }

    [TestMethod]
    public async Task SnapshotIncludesSystemProcessesEvenWhenTheirDetailsAreUnavailable()
    {
        InventoryReadResult<InventoryEntry> snapshot = await new InventoryCollector(TimeProvider.System)
            .ReadAsync(InventorySource.HostProcesses, context.CancellationToken);
        InventoryEntry self = snapshot.Items.Single(item => item.NumericId == Environment.ProcessId);
        Assert.IsNotNull(self.ProcessStartedAt);
        Assert.IsNotNull(self.ExecutablePath);
        Assert.IsTrue(snapshot.Items.All(item => item.CommandLine is null));
        if (OperatingSystem.IsWindows())
        {
            Assert.IsNotNull(self.RunAs);
            Assert.Contains(item => item.NumericId == 4 && item.ProcessStartedAt.HasValue, snapshot.Items);
            Assert.AreEqual(InventoryReadStatus.Partial, snapshot.Status);
        }
        else if (OperatingSystem.IsLinux())
        {
            Assert.Contains(item => item.NumericId == 1, snapshot.Items);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        Assert.IsNotEmpty(InventoryChunkBuilder.Build(Guid.CreateVersion7(), 1, InventorySource.HostProcesses,
            now, now, (InventoryOutcome)snapshot.Status, snapshot.Items, snapshot.PartialReason));
    }
}
