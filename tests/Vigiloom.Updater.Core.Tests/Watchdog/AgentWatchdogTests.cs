using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Updater.Core.Updates;
using Vigiloom.Updater.Core.Watchdog;

namespace Vigiloom.Updater.Core.Tests.Watchdog;

[TestClass]
public sealed class AgentWatchdogTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("vigiloom-watchdog-");
    private readonly TestClock clock = new();
    private readonly AgentService service = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    private AgentWatchdog Create() => new(root.CreateSubdirectory("updater").FullName, service, service, gate, clock);

    [TestCleanup]
    public void Cleanup()
    {
        gate.Dispose();
        root.Delete(true);
    }

    [TestMethod]
    public async Task AdminRestartDoesNotRunTwiceAfterLostResponseOrDuringMaintenance()
    {
        Guid id = Guid.CreateVersion7();
        Assert.IsTrue((await Create().RestartAsync(id, CancellationToken.None)).Succeeded);
        Assert.IsTrue((await Create().RestartAsync(id, CancellationToken.None)).Succeeded);
        Assert.AreEqual(1, service.Starts);
        service.Update = new(Guid.CreateVersion7(), "before", "after", UpdatePhase.Verifying, clock.GetUtcNow(), []);
        Assert.IsFalse((await Create().RestartAsync(Guid.CreateVersion7(), CancellationToken.None)).Succeeded);
        Assert.AreEqual(1, service.Starts);
    }

    [TestMethod]
    public async Task FailedStartConsumesBudgetAcrossUpdaterRestarts()
    {
        service.FailStart = true;
        await Assert.ThrowsExactlyAsync<IOException>(() => Create().CheckAsync(CancellationToken.None));
        Assert.AreEqual(1, gate.CurrentCount);
        service.FailStart = false;
        AgentWatchdog next = Create();
        Observation waiting = await next.CheckAsync(CancellationToken.None);
        Assert.AreEqual(1, waiting.Attempts);
        Assert.IsFalse(waiting.RestartRequested);
        clock.Advance(30);
        Assert.IsTrue((await next.CheckAsync(CancellationToken.None)).RestartRequested);
        Assert.AreEqual(2, service.Starts);
    }

    [TestMethod]
    public async Task NoStartDuringUpdateOrAfterManualStopBetweenObservations()
    {
        AgentWatchdog watchdog = Create();
        await gate.WaitAsync(CancellationToken.None);
        Assert.AreEqual(AgentCondition.Maintenance, (await watchdog.CheckAsync(CancellationToken.None)).Condition);
        gate.Release();
        service.Update = new(Guid.CreateVersion7(), "before", "after", UpdatePhase.Verifying, clock.GetUtcNow(), []);
        Assert.AreEqual(AgentCondition.Maintenance, (await watchdog.CheckAsync(CancellationToken.None)).Condition);
        service.Update = null;
        service.StopOnCheck = true;
        Assert.IsFalse((await watchdog.CheckAsync(CancellationToken.None)).RestartRequested);
        Assert.AreEqual(0, service.Starts);
    }

    [TestMethod]
    public async Task DoesNotActWithoutDurableBudget()
    {
        AgentWatchdog watchdog = Create();
        root.CreateSubdirectory("updater/watchdog.json.tmp");
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => watchdog.CheckAsync(CancellationToken.None));
        Assert.AreEqual(0, service.Starts);
        Assert.AreEqual(1, gate.CurrentCount);
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(int seconds) => now = now.AddSeconds(seconds);
    }

    private sealed class AgentService : IAgentServiceProbe, IUpdateJournal
    {
        public bool FailStart { get; set; }
        public bool StopOnCheck { get; set; }
        public int Starts { get; private set; }
        public UpdateState? Update { get; set; }
        private bool stopped;
        public Task<ServiceObservation> ObserveAsync(CancellationToken token)
        {
            ServiceObservation observation = new(stopped ? ServiceState.Stopped : ServiceState.Failed);
            stopped = StopOnCheck;
            return Task.FromResult(observation);
        }
        public Task<UpdateState?> ReadAsync(CancellationToken token) => Task.FromResult(Update);
        public Task StartAsync(CancellationToken token)
        {
            Starts++;
            if (FailStart) throw new IOException();
            return Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken token) => throw new AssertFailedException();
        public Task<string> GetSelectedDirectoryAsync(CancellationToken token) => throw new AssertFailedException();
        public Task SelectVersionAsync(string versionDirectory, CancellationToken token) => throw new AssertFailedException();
        public Task<bool> WaitHealthyAsync(CancellationToken token) => throw new AssertFailedException();
        public Task WriteAsync(UpdateState state, CancellationToken token) => throw new AssertFailedException();
    }
}
