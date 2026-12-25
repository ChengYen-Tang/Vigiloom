using Vigiloom.Contracts.Publishing;

namespace Vigiloom.Network;

/// <summary>Combines overlapping anonymous status reads only until the first policy lookup starts.</summary>
internal sealed class PublicPingReads(CancellationToken stopping, int joinMilliseconds = 1) : IDisposable
{
    internal const int MaximumBatchSize = 50;
    internal const int DirectReads = 4;

    // Keep light traffic on the single-device path. Under load, wait briefly for a slot, then proceed
    // even if a slow dependency has not released it. This is not a concurrency cap.
    private readonly SemaphoreSlim available = new(DirectReads, DirectReads);
    private readonly Lock gate = new();
    private Batch? pending;

    public async Task<PublicDevice?> ReadAsync(Guid id, PublicPing reader, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (available.Wait(0))
        {
            try { return await reader.ReadAsync(id, token); }
            finally { available.Release(); }
        }

        Batch batch;
        bool leader;
        lock (gate)
        {
            leader = pending is null;
            batch = pending ??= new();
            batch.Requests.Add((id, token));
            if (batch.Requests.Count == MaximumBatchSize) pending = null;
        }
        if (leader)
        {
            bool acquired = await available.WaitAsync(joinMilliseconds);
            lock (gate)
                if (pending == batch) pending = null;
            try
            {
                if (batch.Requests.Count == 1) return await reader.ReadAsync(id, token);
                await batch.DispatchAsync(reader, stopping);
            }
            finally
            {
                if (acquired) available.Release();
            }
        }
        Dictionary<Guid, PublicDevice> devices = await batch.Result.Task.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        return devices.GetValueOrDefault(id);
    }

    public void Dispose() => available.Dispose();

    private sealed class Batch
    {
        internal List<(Guid Id, CancellationToken Token)> Requests { get; } = [];
        internal TaskCompletionSource<Dictionary<Guid, PublicDevice>> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async Task DispatchAsync(PublicPing reader, CancellationToken stopping)
        {
            // The leader keeps its request scope alive. One disconnect must not cancel the others.
            using CancellationTokenSource shared = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            int remaining = Requests.Count;
            void Disconnect()
            {
                if (Interlocked.Decrement(ref remaining) == 0) shared.Cancel();
            }

            CancellationTokenRegistration[] registrations = new CancellationTokenRegistration[Requests.Count];
            try
            {
                for (int i = 0; i < Requests.Count; ++i)
                    registrations[i] = Requests[i].Token.UnsafeRegister(_ => Disconnect(), null);
                Guid[] ids = Requests.Where(x => !x.Token.IsCancellationRequested).Select(x => x.Id).Distinct().ToArray();
                PublicDevice[] values = await reader.ReadBatchAsync(ids, shared.Token);
                Result.SetResult(values.ToDictionary(item => item.Id));
            }
            catch (OperationCanceledException ex) { Result.SetCanceled(ex.CancellationToken); }
            catch (Exception ex) { Result.SetException(ex); }
            finally
            {
                foreach (CancellationTokenRegistration registration in registrations) registration.Dispose();
            }
        }
    }
}
