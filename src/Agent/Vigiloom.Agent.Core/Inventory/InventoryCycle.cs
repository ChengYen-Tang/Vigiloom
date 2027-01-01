using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Agent.Core.Transport;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Core.Inventory;

public enum InventoryCycleKind { Queued, QueuedFailure, Waiting, Complete, Rejected, Unavailable, OwnerChanged, QueueFull, TooLarge, ServerUnsupported }
public sealed record InventoryCycleResult(InventoryCycleKind Kind, InventorySource Source);

/// <summary>Coordinates one source generation; the caller must hold the inventory producer lease.</summary>
public sealed class InventoryCycle(InventoryStatusClient statusClient, TimeProvider clock,
    Action<AgentSettingsOwner, bool>? processUsageSupport = null)
{
    internal static InventoryReadResult<InventoryEntry> WithoutRpmUpdates(InventoryReadResult<InventoryEntry> read) =>
        read.Items.Any(x => x.RpmUpdates is not null)
            ? read with { Items = read.Items.Select(x => x with { RpmUpdates = null, RpmRelease = null }).ToArray() }
            : read;

    public async Task<InventoryCycleResult> RunAsync(IdentityVault vault, Uri server, InventorySource source,
        Func<InventorySource, CancellationToken, Task<InventoryReadResult<InventoryEntry>>> collect, CancellationToken token,
        AgentSettingsOwner? expectedOwner = null,
        Func<Func<CancellationToken, Task<EnqueueResult>>, CancellationToken, Task<EnqueueResult>>? enqueueUnderBudget = null)
    {
        ArgumentNullException.ThrowIfNull(collect);
        if (!Enum.IsDefined(source)) throw new ArgumentOutOfRangeException(nameof(source));
        InventoryStatusResult? status = await statusClient.ReadAsync(vault, server, token);
        if (status.Kind != InventoryStatusResultKind.Success || status.Owner is null || status.Sources is null)
            return new(status.Kind == InventoryStatusResultKind.OwnerChanged ? InventoryCycleKind.OwnerChanged : InventoryCycleKind.Unavailable, source);
        if (expectedOwner is not null && status.Owner != expectedOwner) return new(InventoryCycleKind.OwnerChanged, source);
        AgentSettingsOwner owner = status.Owner;
        processUsageSupport?.Invoke(owner, status.SupportsProcessUsage);
        DurableBatchQueue queue = new(vault, owner.AgentId);
        InventoryOutstanding? pending = await queue.ReadOutstandingInventoryAsync(owner, token);
        if (pending is not null)
        {
            InventoryReconcileResult reconciliation = await queue.ReconcileInventoryAsync(owner, pending, status, token);
            return new(reconciliation switch
            {
                InventoryReconcileResult.Pending => InventoryCycleKind.Waiting,
                InventoryReconcileResult.Completed => InventoryCycleKind.Complete,
                InventoryReconcileResult.Rejected => InventoryCycleKind.Rejected,
                InventoryReconcileResult.OwnerChanged or InventoryReconcileResult.OutstandingChanged => InventoryCycleKind.OwnerChanged,
                _ => throw new InvalidOperationException("Unknown inventory reconciliation result.")
            }, pending.Source);
        }
        // A lost local queue must wait for central staging to finish or expire before beginning another source.
        if (status.Sources.Any(x => x.ActiveGeneration is not null)) return new(InventoryCycleKind.Waiting, source);
        if (source > InventorySource.HostVolumes && !status.SupportsProcessSources)
            return new(InventoryCycleKind.ServerUnsupported, source);
        if (source == InventorySource.WindowsUpdate && !status.SupportsWindowsUpdate)
            return new(InventoryCycleKind.ServerUnsupported, source);
        InventoryReadResult<InventoryEntry>? read = await collect(source, token);
        if (!Enum.IsDefined(read.Status)) throw new InvalidDataException("Invalid inventory collection status.");
        InventoryStatusResult? afterRead = await statusClient.ReadAsync(vault, server, token);
        if (afterRead.Kind != InventoryStatusResultKind.Success || afterRead.Owner != owner || afterRead.Sources is null)
            return new(afterRead.Kind == InventoryStatusResultKind.OwnerChanged || afterRead.Owner is not null && afterRead.Owner != owner
                ? InventoryCycleKind.OwnerChanged : InventoryCycleKind.Unavailable, source);
        if (afterRead.SupportsProcessUsage != status.SupportsProcessUsage)
            processUsageSupport?.Invoke(owner, afterRead.SupportsProcessUsage);
        if (afterRead.Sources.Any(x => x.ActiveGeneration is not null)) return new(InventoryCycleKind.Waiting, source);
        if (source > InventorySource.HostVolumes && !afterRead.SupportsProcessSources)
            return new(InventoryCycleKind.ServerUnsupported, source);
        if (source == InventorySource.WindowsUpdate && !afterRead.SupportsWindowsUpdate)
            return new(InventoryCycleKind.ServerUnsupported, source);
        if (source == InventorySource.WindowsUpdate && !afterRead.SupportsWindowsUpdateRelationships &&
            read.Items.Any(x => x.UpdateServerSelection is not null || x.UpdateServiceId is not null || x.UpdateSupersededIds is not null))
            read = read with { Items = read.Items.Select(x => x with { UpdateServerSelection = null, UpdateServiceId = null, UpdateSupersededIds = null }).ToArray() };
        if (source == InventorySource.HostSystem && !afterRead.SupportsWindowsUpdate && read.Items.Any(x => x.WindowsInstallationType is not null))
            read = read with { Items = read.Items.Select(x => x with { WindowsInstallationType = null }).ToArray() };
        // Only downgrade newly collected evidence; never rewrite a durable queued batch.
        if (source == InventorySource.HostProcesses && !afterRead.SupportsProcessUsage && read.Items.Any(x => x.Usage is not null))
            read = read with { Items = read.Items.Select(x => x with { Usage = null }).ToArray() };
        if (source == InventorySource.LinuxRpm && !afterRead.SupportsRpmUpdates)
            read = WithoutRpmUpdates(read);
        if (source == InventorySource.LinuxDpkg && !afterRead.SupportsDpkgSource &&
            read.Items.Any(x => x.SourcePackageName is not null || x.SourcePackageVersion is not null))
            read = read with { Items = read.Items.Select(x => x with { SourcePackageName = null, SourcePackageVersion = null }).ToArray() };
        if (source == InventorySource.HostSystem && !afterRead.SupportsWindowsRelease &&
            read.Items.Any(x => x.WindowsEdition is not null || x.WindowsRelease is not null || x.WindowsBuild is not null || x.WindowsRevision is not null))
            read = read with { Items = read.Items.Select(x => x with { WindowsEdition = null, WindowsRelease = null, WindowsBuild = null, WindowsRevision = null, WindowsInstallationType = null }).ToArray() };
        long highWater = afterRead.Sources.SingleOrDefault(x => x.Source == source)?.HighWaterGeneration ?? 0;
        long generation = await queue.ReserveInventoryGenerationAsync(owner, source, highWater, token);
        DateTimeOffset now = clock.GetUtcNow();
        Guid snapshotId = Guid.CreateVersion7();
        bool fallback = false;
        async Task<EnqueueResult> BuildAndEnqueueAsync(CancellationToken cancellationToken)
        {
            IReadOnlyList<QueuedBatch> batches;
            try { batches = InventoryChunkBuilder.Build(snapshotId, generation, source, now, now, (InventoryOutcome)read.Status, read.Items, read.PartialReason); }
            catch (ArgumentException)
            {
                // An oversized or invalid source is a failed read, never a complete empty snapshot.
                batches = InventoryChunkBuilder.Build(snapshotId, generation, source, now, now, InventoryOutcome.Error, []);
                fallback = true;
            }
            EnqueueResult result = await queue.EnqueueInventoryForOwnerAsync(batches, owner, source, generation, snapshotId, cancellationToken);
            if (result == EnqueueResult.ExceedsCapacity && !fallback)
            {
                // A snapshot larger than the configured queue can never fit by waiting for a drain.
                // Send a small failed-read outcome instead; the previous complete snapshot remains current.
                batches = InventoryChunkBuilder.Build(snapshotId, generation, source, now, now, InventoryOutcome.Error, []);
                fallback = true;
                result = await queue.EnqueueInventoryForOwnerAsync(batches, owner, source, generation, snapshotId, cancellationToken);
            }
            return result;
        }
        EnqueueResult queued = enqueueUnderBudget is null ? await BuildAndEnqueueAsync(token) : await enqueueUnderBudget(BuildAndEnqueueAsync, token);
        return new(queued switch
        {
            EnqueueResult.Queued or EnqueueResult.AlreadyQueued => fallback ? InventoryCycleKind.QueuedFailure : InventoryCycleKind.Queued,
            EnqueueResult.Full => InventoryCycleKind.QueueFull,
            EnqueueResult.ExceedsCapacity => InventoryCycleKind.TooLarge,
            EnqueueResult.OwnerChanged or EnqueueResult.ConflictingBatch => InventoryCycleKind.OwnerChanged,
            EnqueueResult.InventoryOutstanding => InventoryCycleKind.Waiting,
            _ => throw new InvalidOperationException("Unknown inventory queue result.")
        }, source);
    }
}
