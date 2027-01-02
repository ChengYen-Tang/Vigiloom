using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Agent.Hosting;
using Vigiloom.Agent.Hosting.Diagnostics;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Diagnostics;

namespace Vigiloom.Agent.Tests.Diagnostics;

[TestClass]
public sealed class LocalDiagnosticsTests
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("vigiloom-diagnostics-");

    [TestCleanup]
    public void Cleanup() => root.Delete(true);

    [TestMethod]
    public void JournalBoundsSizeCountAndAgeAcrossRestarts()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DiagnosticEntry entry = new(now, "Event0");
        int bytes = JsonSerializer.SerializeToUtf8Bytes(entry).Length + 1;
        for (int i = 0; i < 10; ++i)
            new RollingJournal(root.FullName, bytes).Append(entry with { Event = $"Event{i}" });

        FileInfo[] files = root.GetFiles("*.jsonl");
        Assert.HasCount(4, files);
        Assert.IsTrue(files.All(file => file.Length == bytes));
        Assert.AreSequenceEqual(new[] { "Event9", "Event8", "Event7", "Event6" },
            files.OrderBy(file => file.Name).Select(file => JsonSerializer.Deserialize<DiagnosticEntry>(File.ReadAllText(file.FullName))!.Event));
        foreach (FileInfo file in files) file.LastWriteTimeUtc = now.UtcDateTime.AddDays(-3);
        new RollingJournal(root.FullName).Append(new(now, "New"));
        Assert.HasCount(1, root.GetFiles("*.jsonl"));
        Assert.AreEqual("New", JsonSerializer.Deserialize<DiagnosticEntry>(File.ReadAllText(Path.Combine(root.FullName, "agent.0.jsonl")))!.Event);
    }

    [TestMethod]
    public void InterruptedWriteCannotCorruptTheNextEntry()
    {
        string path = Path.Combine(root.FullName, "agent.0.jsonl");
        File.WriteAllText(path, "{");
        new RollingJournal(root.FullName).Append(new(DateTimeOffset.UtcNow, "Started"));
        Assert.AreEqual("Started", JsonSerializer.Deserialize<DiagnosticEntry>(File.ReadAllText(path))!.Event);
    }

    [TestMethod]
    public void ProgressSeparatesRejectionAndNoWorkFromSuccessfulDelivery()
    {
        FakeTimeProvider clock = new();
        AgentDiagnostics diagnostics = new(clock);
        AgentModuleFailures modules = new(clock, diagnostics);
        AgentSettingsOwner owner = new(Guid.CreateVersion7(), "https://localhost/", "agent");
        DateTimeOffset before = clock.GetUtcNow();
        diagnostics.Heartbeat("Accepted", null, null);
        diagnostics.Delivery(BatchSendResult.Delivered, null);
        modules.ReportSuccess(owner, AgentModule.Logs);
        clock.Advance(TimeSpan.FromMinutes(1));
        diagnostics.Heartbeat("Unavailable", null, null);
        diagnostics.Delivery(BatchSendResult.NoPendingBatch, null);
        modules.Reset(owner, AgentModule.Logs);
        AgentPulse pulse = diagnostics.Snapshot(30);
        Assert.AreEqual(before, pulse.CollectedAt);
        Assert.AreEqual(before, pulse.HeartbeatAccepted);
        Assert.AreEqual(before, pulse.DeliveredAt);
        Assert.AreEqual(clock.GetUtcNow(), pulse.HeartbeatAttempt);
        Assert.AreEqual("Unavailable", pulse.HeartbeatResult);
    }

    [TestMethod]
    public void LogOnlyCapturesSafeExceptionMetadataAndBoundsBacklog()
    {
        AgentDiagnostics diagnostics = new(TimeProvider.System);
        for (int i = 0; i < 500; i++) diagnostics.Record("Started");
        try { throw new IOException("credential-test-secret"); }
        catch (IOException error) { diagnostics.Record("Sampling", error); }
        Assert.AreEqual(128, diagnostics.Events.Count);
        DiagnosticEntry? last = null;
        while (diagnostics.Events.TryRead(out DiagnosticEntry? entry)) last = entry;
        Assert.IsNotNull(last);
        Assert.AreEqual("IOException", last.Error);
        Assert.IsNotEmpty(last.Frames!);
        Assert.DoesNotContain("credential-test-secret", JsonSerializer.Serialize(last));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorkerStopsCleanlyEvenIfDirectoryIsUnavailable(bool blocked)
    {
        string directory = Path.Combine(root.FullName, "diagnostics");
        if (blocked) File.WriteAllText(directory, "unchanged");
        ConfigurationManager config = new() { ["Vigiloom:Agent:StateDirectory"] = root.FullName };
        AgentDiagnostics diagnostics = new(TimeProvider.System);
        diagnostics.Record("BeforeShutdown");
        using DiagnosticWorker worker = new(diagnostics, new(), config, TimeProvider.System, NullLogger<DiagnosticWorker>.Instance);
        await worker.StartAsync(CancellationToken.None);
        await worker.StopAsync(CancellationToken.None);
        await worker.ExecuteTask!;
        if (blocked)
        {
            Assert.AreEqual("unchanged", File.ReadAllText(directory));
            return;
        }
        AgentPulse? pulse = JsonSerializer.Deserialize<AgentPulse>(File.ReadAllText(Path.Combine(directory, "pulse.json")));
        Assert.IsTrue(pulse?.Stopping);
        Assert.IsFalse(File.Exists(Path.Combine(directory, "pulse.json.tmp")));
        Assert.Contains("BeforeShutdown", File.ReadAllText(Path.Combine(directory, "agent.0.jsonl")));
    }
}
