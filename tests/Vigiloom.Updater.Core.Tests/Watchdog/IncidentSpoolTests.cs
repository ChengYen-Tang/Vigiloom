using System.Text.Json;
using Vigiloom.Contracts.Agent.Diagnostics;
using Vigiloom.Updater.Core.Updates;
using Vigiloom.Updater.Core.Watchdog;

namespace Vigiloom.Updater.Core.Tests.Watchdog;

[TestClass]
public sealed class IncidentSpoolTests(TestContext context)
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("vigiloom-incidents-");
    private readonly Guid device = Guid.CreateVersion7();
    private readonly Guid agent = Guid.CreateVersion7();
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(100);
    private IncidentSpool Create() => new(root.CreateSubdirectory("updater").FullName, device, agent);

    private static Observation Crash(int sec, int exit = 1, bool restart = false) =>
        new(Start.AddSeconds(sec), AgentCondition.Failed, new(ServiceState.Failed, ExitCode: exit), null, 1, false, restart);

    [TestCleanup]
    public void Cleanup() => root.Delete(true);

    [TestMethod]
    public async Task SegmentRenamedDuringReadDoesNotCrowdOutEarlierEvidence()
    {
        byte[] moving = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 80)
            .Select(i => JsonSerializer.Serialize(new JournalEvent(Start.AddSeconds(i), "Pulse")) + "\n")));
        byte[] older = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new JournalEvent(Start, "Started")) + "\n");
        JournalEvent[] result = await DiagnosticFiles.ReadSegmentsAsync(Start, Start.AddSeconds(90),
            slot => Task.FromResult<byte[]?>(slot switch { 0 or 1 => moving, 2 => older, _ => null }));
        Assert.HasCount(81, result);
        Assert.AreEqual("Started", result[0].Event);
    }

    [TestMethod]
    public async Task CollectsOnlyBoundedWindowAndTypedFieldsAcrossRestarts()
    {
        string path = Path.Combine(root.CreateSubdirectory("agent/diagnostics").FullName, "agent.0.jsonl");
        string Row(int seconds, string name) => JsonSerializer.Serialize(new { At = Start.AddSeconds(seconds), Event = name,
            RequestBody = "never send this" }) + "\n";
        await File.WriteAllTextAsync(path, Row(-301, "Expired") + Row(-300, "Started") + Row(-10, "vla_secret") +
            Row(-1, "Pulse") + "{partial", context.CancellationToken);
        IncidentSpool spool = Create();
        await spool.ObserveAsync(Crash(0), context.CancellationToken);
        Guid id = spool.Pending.Single().Id;
        Assert.IsNull(spool.Package(id));
        await File.WriteAllTextAsync(path, Row(1, "After") + Row(60, "Stopping") + Row(61, "Future"), context.CancellationToken);
        spool = Create();
        await spool.ObserveAsync(Crash(65), context.CancellationToken);
        DiagnosticSnapshot snapshot = IncidentSpool.Unpack(spool.Package(id)!);
        Assert.AreSequenceEqual(new[] { "Started", "Pulse", "After", "Stopping" },
            snapshot.Events.Select(e => e.Event).ToArray());
        Assert.IsFalse(JsonSerializer.Serialize(snapshot).Contains("never send this", StringComparison.Ordinal));
        Assert.AreEqual(1, spool.Pending.Single().Occurrences);
        Assert.AreEqual(id, snapshot.Id);
        Assert.AreEqual(1, snapshot.Services.Single().ExitCode);
    }

    [TestMethod]
    public async Task RepeatedObservationsAndOldAcknowledgementsDoNotLoseOrDuplicateOccurrences()
    {
        IncidentSpool spool = Create();
        await spool.ObserveAsync(Crash(0, restart: true), context.CancellationToken);
        await spool.ObserveAsync(Crash(10), context.CancellationToken);
        await spool.ObserveAsync(Crash(60, restart: true), context.CancellationToken);
        DiagnosticIncident before = spool.Pending.Single();
        Assert.AreEqual(2, before.Occurrences);
        await spool.ObserveAsync(Crash(70), context.CancellationToken);
        await spool.ObserveAsync(Crash(80), context.CancellationToken, acknowledged: [before]);
        DiagnosticIncident latest = spool.Pending.Single();
        Assert.AreEqual(3, latest.Occurrences);
        Assert.AreEqual(before.Id, latest.Id);
        Assert.IsNotNull(spool.Package(before.Id));
        await spool.ObserveAsync(Crash(90), context.CancellationToken, acknowledged: [latest]);
        Assert.IsNull(spool.Package(before.Id));
        spool = Create();
        await spool.ObserveAsync(Crash(100), context.CancellationToken);
        Assert.IsEmpty(spool.Pending);
    }

    [TestMethod]
    public async Task BoundedEvenWithDistinctFailuresAndManualCollectionDuringOutage()
    {
        IncidentSpool spool = Create();
        for (int i = 0; i < 50; i++) await spool.ObserveAsync(Crash(i, i), context.CancellationToken);
        Guid manual = Guid.CreateVersion7();
        await spool.ObserveAsync(Crash(60, 49), context.CancellationToken, manual);
        await spool.ObserveAsync(Crash(120, 49), context.CancellationToken, manual);
        Assert.HasCount(DiagnosticLimits.MaxIncidents, spool.Pending);
        Assert.AreEqual(4, spool.Pending.Count(i => spool.Package(i.Id) is not null));
        Assert.IsNotNull(spool.Package(manual));
        await spool.ObserveAsync(Crash(0) with { At = Start.AddDays(15), Condition = AgentCondition.Running }, context.CancellationToken);
        Assert.IsEmpty(spool.Pending);
    }

    [TestMethod]
    public async Task NeverDeliversAnEarlierRegistrationsEvidence()
    {
        await Create().ObserveAsync(Crash(0), context.CancellationToken);
        IncidentSpool replacement = new(root.CreateSubdirectory("updater").FullName, device, Guid.CreateVersion7());
        await replacement.ObserveAsync(Crash(65) with { Condition = AgentCondition.Running }, context.CancellationToken);
        Assert.IsEmpty(replacement.Pending);
    }
}
