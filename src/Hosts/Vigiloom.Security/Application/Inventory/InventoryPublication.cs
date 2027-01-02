using System.Text.Json;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Messaging;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Domain.Inventory;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Application.Detection;
using Vigiloom.Contracts.Events;

namespace Vigiloom.Security.Application.Inventory;

/// <summary>Verifies and publishes a ready generation inside the caller's locked transaction.</summary>
internal static class InventoryPublication
{
    internal static async Task FinishAsync(SecurityAnalysisDbContext db, InventorySourceState state,
        InventorySnapshot snapshot, DateTimeOffset now, CancellationToken cancellationToken, IDetectionTimelineWriter? timeline = null,
        EventOutbox? events = null)
    {
        if (state.AgentId != snapshot.AgentId || state.Source != snapshot.Source ||
            state.ActiveGeneration != snapshot.Generation || snapshot.Status != InventorySnapshotStatus.Staging ||
            snapshot.ReceivedChunks != snapshot.ChunkCount)
            throw new InvalidOperationException("Only the active, fully received snapshot can be finalized.");

        InventoryChunk[]? incoming = await ReadVerifiedAsync(db, snapshot, cancellationToken);
        InventorySnapshotStatus status = incoming is null ? InventorySnapshotStatus.Rejected :
            snapshot.Outcome == InventoryOutcome.Complete ? InventorySnapshotStatus.Complete : InventorySnapshotStatus.Partial;

        // New observation sources retain one partial result separately from their complete
        // baseline. Never derive removals from it, and replace it on the next finished pass.
        if (status == InventorySnapshotStatus.Partial && snapshot.Outcome == InventoryOutcome.Partial &&
            state.Source > InventorySource.HostVolumes)
        {
            long? previousGeneration = state.LastStatus == InventorySnapshotStatus.Partial && state.LastOutcome == InventoryOutcome.Partial
                ? state.LastAttemptGeneration : state.CurrentGeneration;
            if (previousGeneration is long previous)
            {
                InventorySnapshot previousSnapshot = await db.InventorySnapshots.SingleAsync(x => x.AgentId == state.AgentId &&
                    x.Source == state.Source && x.Generation == previous, cancellationToken);
                InventoryChunk[] previousChunks = await ReadVerifiedAsync(db, previousSnapshot, cancellationToken)
                    ?? throw new InvalidOperationException("The previous inventory observation failed verification.");
                IEnumerable<InventoryChange> observed = InventoryChanges.Compare(previousChunks.SelectMany(x => x.Items), incoming!.SelectMany(x => x.Items))
                    .Where(x => x.Kind != InventoryChangeKind.Removed)
                    .Select(x => x with { Kind = x.Kind == InventoryChangeKind.Added ? InventoryChangeKind.NewlyObserved : InventoryChangeKind.ObservedModified });
                await WriteChangesAsync(observed);
            }
        }
        await InventoryStaging.ClearLastPartialAsync(db, state, cancellationToken);

        if (status == InventorySnapshotStatus.Complete)
        {
            if (state.CurrentGeneration is long oldGeneration)
            {
                InventorySnapshot old = await db.InventorySnapshots.SingleAsync(x => x.AgentId == state.AgentId &&
                    x.Source == state.Source && x.Generation == oldGeneration, cancellationToken);
                if (old.Status != InventorySnapshotStatus.Complete)
                    throw new InvalidOperationException("The current inventory snapshot is not complete.");
                InventoryChunk[] prior = await ReadVerifiedAsync(db, old, cancellationToken)
                    ?? throw new InvalidOperationException("The current inventory snapshot failed verification.");
                IReadOnlyList<InventoryChange> changes = InventoryChanges.Compare(prior.SelectMany(x => x.Items), incoming!.SelectMany(x => x.Items));
                await InventoryStaging.DeleteChunksAsync(db, old, cancellationToken);
                await WriteChangesAsync(changes);
                db.InventorySnapshots.Remove(old);
            }
            if (events is not null && state.Source == InventorySource.HostNetwork)
            {
                AgentNetworkReported report = new(snapshot.DeviceId, snapshot.AgentId, snapshot.DeviceGeneration, snapshot.Generation);
                await events.WriteAsync(new(Guid.CreateVersion7(), nameof(AgentNetworkReported), JsonSerializer.Serialize(report)), db, cancellationToken);
            }
            state.CurrentGeneration = snapshot.Generation;
            state.LastCompleteAt = snapshot.ObservedAt;
        }
        else
        {
            // Failure or a partial read may never imply removal from the previous snapshot.
            if (status != InventorySnapshotStatus.Partial || snapshot.Outcome != InventoryOutcome.Partial ||
                state.Source <= InventorySource.HostVolumes)
                await InventoryStaging.DeleteChunksAsync(db, snapshot, cancellationToken);
        }

        snapshot.Status = status;
        snapshot.FinishedAt = now;
        state.ClosedGeneration = snapshot.Generation;
        state.ActiveGeneration = null;
        state.LastAttemptAt = now;
        state.LastAttemptGeneration = snapshot.Generation;
        state.LastOutcome = snapshot.Outcome;
        state.LastStatus = status;
        state.LastRejectionReason = status == InventorySnapshotStatus.Rejected ? InventoryRejectionReason.Integrity : null;
        await db.SaveChangesAsync(cancellationToken);

        async Task WriteChangesAsync(IEnumerable<InventoryChange> changes)
        {
            List<InventoryChangeRecord> batch = new(128);
            foreach (InventoryChange? change in changes)
            {
                string key = change.After?.Key ?? change.Before!.Key;
                batch.Add(new InventoryChangeRecord(snapshot, now, (int)change.Kind, key,
                    ChangeJson(change.Before), ChangeJson(change.After)));
                if (batch.Count == 128) await SaveBatchAsync();
            }
            if (batch.Count > 0) await SaveBatchAsync();

            async Task SaveBatchAsync()
            {
                db.InventoryChanges.AddRange(batch);
                await db.SaveChangesAsync(cancellationToken);
                if (timeline is not null)
                    await timeline.WriteAsync(db, batch.Select(record => new EventTimelineEntry("inventory", record.ObservedAt, record.DeviceId, "device",
                        $"資產盤點變更：{record.Key}", $"來源 {record.Source}；類型 {record.Kind}；Agent {record.AgentId:D}；世代 {record.Generation}",
                        $"/devices/{record.DeviceId:D}")).ToArray(), cancellationToken);
                foreach (InventoryChangeRecord? record in batch) db.Entry(record).State = EntityState.Detached;
                batch.Clear();
            }
        }
    }

    // Usage is transient even when a real process identity change is recorded.
    private static string? ChangeJson(InventoryEntry? item) =>
        item is null ? null : JsonSerializer.Serialize(item.Usage is null ? item : item with { Usage = null });

    internal static async Task<InventoryChunk[]?> ReadVerifiedAsync(SecurityAnalysisDbContext db,
        InventorySnapshot snapshot, CancellationToken cancellationToken)
    {
        IAsyncEnumerable<byte[]> payloads = db.InventoryChunks.AsNoTracking().Where(x => x.AgentId == snapshot.AgentId &&
            x.Source == snapshot.Source && x.Generation == snapshot.Generation)
            .OrderBy(x => x.ChunkIndex).Select(x => x.Payload).AsAsyncEnumerable();
        List<InventoryChunk> chunks = new(snapshot.ChunkCount);
        int members = 0;
        await foreach (byte[]? payload in payloads.WithCancellation(cancellationToken))
        {
            if (!InventoryChunkCodec.TryRead(payload, out InventoryChunk? chunk) ||
                !InventoryManifest.Matches(snapshot, new InventoryOwner(snapshot.AgentId, snapshot.DeviceId, snapshot.DeviceGeneration), chunk!))
                return null;
            foreach (InventoryEntry? item in chunk!.Items)
            {
                members += item.MemberCount;
                if (members > InventoryChunkCodec.MaximumSnapshotMembers) return null;
            }
            chunks.Add(chunk);
        }
        return SnapshotVerification.IsComplete(chunks) ? chunks.ToArray() : null;
    }
}
