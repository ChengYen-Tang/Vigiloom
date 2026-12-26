using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.Network.Application;

/// <summary>A bounded scan; the SQL store arbitrates leases across processes.</summary>
public sealed class PingRunner(PingSettings settings, PingStore store, IPingProbe probe, TimeProvider clock, ChangeSignals? changes = null)
{
    public async Task<string?> RunOnceAsync(CancellationToken token, string? revision = null, bool refreshCatalog = true)
    {
        PingSettingsSnapshot current = await settings.GetOrCreateAsync(token);
        string? applied = refreshCatalog || revision is null ? await store.ReconcileAsync(current, token, revision) : revision;
        DateTimeOffset cutoff = await store.ClaimCutoffAsync(token);
        List<Task> running = new(current.MaxConcurrency);
        int stopClaiming = 0;
        try
        {
            while (Volatile.Read(ref stopClaiming) == 0)
            {
                int available = current.MaxConcurrency - running.Count;
                if (available > 0)
                {
                    IReadOnlyList<PingLease> leases = await store.ClaimAsync(current,
                        Math.Min(PingTargetVerification.MaximumBatchSize, available), cutoff, token);
                    // The cutoff is fixed. Drain this scan once instead of rechecking an empty queue
                    // after each completion. The next poll also picks up rows skipped by READPAST.
                    if (leases.Count == 0) break;
                    Task<bool[]> verification = store.GetCurrentAsync(leases, token);
                    for (int i = 0; i < leases.Count; i++) running.Add(MeasureAsync(leases[i], verification, i));
                    continue;
                }
                await Task.WhenAny(running);
                for (int i = running.Count - 1; i >= 0; i--)
                {
                    Task completed = running[i];
                    if (!completed.IsCompleted) continue;
                    running.RemoveAt(i);
                    await completed;
                }
            }
        }
        finally
        {
            await Task.WhenAll(running);
        }
        return applied;

        async Task MeasureAsync(PingLease lease, Task<bool[]> verification, int position)
        {
            if (!(await verification)[position])
            {
                await store.RefreshDeviceAsync(lease.DeviceId, lease.DeviceVersion, current, token);
                return;
            }
            DateTimeOffset measuredAt = clock.GetUtcNow();
            PingMeasurement? result = await probe.MeasureAsync(lease.Target, current.TimeoutSeconds, token);
            if (!await store.CommitAsync(lease, current, result, measuredAt, "central", token))
                Interlocked.Exchange(ref stopClaiming, 1);
            else changes?.Mark(ChangeArea.Ping);
        }
    }
}
