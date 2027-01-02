using System.Threading.Channels;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Diagnostics;

namespace Vigiloom.Agent.Hosting.Diagnostics;

/// <summary>Typed diagnostics only. Sampling and transport never wait on disk or network I/O here.</summary>
internal sealed class AgentDiagnostics(TimeProvider clock)
{
    private readonly Lock gate = new();
    private readonly Channel<DiagnosticEntry> events = Channel.CreateBounded<DiagnosticEntry>(
        new BoundedChannelOptions(128) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private AgentPulse pulse = new(Environment.ProcessId, AgentRuntimeInfo.Version, clock.GetUtcNow(),
        clock.GetUtcNow(), 0, null, null, null, null, null, null, null, null, false);

    public ChannelReader<DiagnosticEntry> Events => events.Reader;

    public AgentPulse Snapshot(int interval, bool stopping = false)
    {
        lock (gate) return pulse with { RecordedAt = clock.GetUtcNow(), HeartbeatSeconds = interval, Stopping = stopping };
    }

    public void Heartbeat(string result, AgentRuntimeReport? runtime, Exception? error)
    {
        DateTimeOffset now = clock.GetUtcNow();
        bool changed;
        lock (gate)
        {
            changed = pulse.HeartbeatResult != result;
            pulse = pulse with
            {
                HeartbeatAttempt = now, HeartbeatResult = result,
                HeartbeatAccepted = result == nameof(HeartbeatResult.Accepted) ? now : pulse.HeartbeatAccepted,
                CpuPercent = runtime?.CpuPercent, WorkingSetBytes = runtime?.WorkingSetBytes
            };
        }
        if (changed) Record($"Heartbeat.{result}", error);
    }

    public void Delivery(BatchSendResult result, Exception? error)
    {
        string state = result.ToString();
        bool changed;
        lock (gate)
        {
            changed = pulse.DeliveryResult != state;
            if (changed || result == BatchSendResult.Delivered)
                pulse = pulse with { DeliveryResult = state,
                    DeliveredAt = result == BatchSendResult.Delivered ? clock.GetUtcNow() : pulse.DeliveredAt };
        }
        if (changed && result is not (BatchSendResult.Delivered or BatchSendResult.NoPendingBatch))
            Record($"Delivery.{state}", error);
    }

    public void Collected()
    {
        lock (gate) pulse = pulse with { CollectedAt = clock.GetUtcNow() };
    }

    public void Record(string operation, Exception? error = null) =>
        events.Writer.TryWrite(DiagnosticEntry.Failure(clock.GetUtcNow(), operation, error));
}
