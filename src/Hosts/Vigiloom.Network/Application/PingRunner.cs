using Vigiloom.Contracts.Network;

namespace Vigiloom.Network.Application;

/// <summary>A bounded scan; the SQL store arbitrates leases across processes.</summary>
public sealed class PingRunner(PingSettings settings, PingStore store, IPingProbe probe, TimeProvider clock)
{
    public async Task RunOnceAsync(CancellationToken token)
    {
        await settings.EnsureAsync(token);
        PingSettingsSnapshot? current = await settings.GetAsync(token);
        await store.ReconcileAsync(current, token);
        DateTimeOffset cutoff = await store.ClaimCutoffAsync(token);
        const int claimSize = 8;
        List<Task> running = new(current.MaxConcurrency);
        int stopClaiming = 0;
        try
        {
            while (true)
            {
                int available = current.MaxConcurrency - running.Count;
                if (available > 0 && Volatile.Read(ref stopClaiming) == 0)
                {
                    IReadOnlyList<PingLease> leases = await store.ClaimAsync(current, Math.Min(claimSize, available), cutoff, token);
                    foreach (PingLease? lease in leases) running.Add(MeasureAsync(lease));
                    if (leases.Count > 0) continue;
                }
                if (running.Count == 0) return;
                Task completed = await Task.WhenAny(running);
                running.Remove(completed);
                await completed;
            }
        }
        finally
        {
            await Task.WhenAll(running);
        }

        async Task MeasureAsync(PingLease lease)
        {
            if (!await store.IsCurrentAsync(lease, token))
            {
                await store.RefreshDeviceAsync(lease.DeviceId, lease.DeviceVersion, current, token);
                return;
            }
            DateTimeOffset measuredAt = clock.GetUtcNow();
            PingMeasurement? result = await probe.MeasureAsync(lease.Target, current.TimeoutSeconds, token);
            if (!await store.CommitAsync(lease, current, result, measuredAt, "central", token))
                Interlocked.Exchange(ref stopClaiming, 1);
        }
    }
}
