using Microsoft.Data.Sqlite;
using Vigiloom.Agent.Core.Identity;
using Vigiloom.Contracts.Agent;
using Vigiloom.Agent.Core.Configuration;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using System.Security.Cryptography;
using System.Text.Json;
using System.Globalization;

namespace Vigiloom.Agent.Core.Transport;

/// <summary>A persistent, bounded queue of immutable wire payloads belonging to one Agent identity.</summary>
public sealed partial class DurableBatchQueue(IdentityVault vault, Guid agentId, long? capacityBytes = null, int? maximumBatches = null)
{
    public const int MaximumBatchBytes = 1024 * 1024;
    public const int MaximumBatchRecords = 1000;
    // Leave headroom for a 24-hour backlog at one batch per second. The byte
    // limit remains authoritative and bursts can still reach either bound sooner.
    public const int MaximumQueuedBatches = 100_000;
    public const long DefaultCapacityBytes = 256L * 1024 * 1024;
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>Persist an entire sample atomically, or leave the queue unchanged when capacity is insufficient. Keep the batches and payloads unchanged until the call completes.</summary>
    public Task<EnqueueResult> EnqueueManyAsync(IReadOnlyList<QueuedBatch> batches, CancellationToken token) =>
        EnqueueManyCoreAsync(batches, null, null, null, token);

    /// <summary>Atomically verify the registered owner and persist its sample under the same identity lease.</summary>
    public Task<EnqueueResult> EnqueueManyForOwnerAsync(IReadOnlyList<QueuedBatch> batches, AgentSettingsOwner owner, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(owner);
        return EnqueueManyCoreAsync(batches, owner, null, null, token);
    }

    /// <summary>Atomically queues one complete source generation and its durable outstanding marker.</summary>
    public Task<EnqueueResult> EnqueueInventoryForOwnerAsync(IReadOnlyList<QueuedBatch> batches, AgentSettingsOwner owner,
        InventorySource source, long generation, Guid snapshotId, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentNullException.ThrowIfNull(owner);
        if (!Enum.IsDefined(source) || generation < 1 || snapshotId.Version != 7 || batches.Count is < 1 or > InventoryChunkCodec.MaximumChunks)
            throw new ArgumentException("Invalid inventory generation.");
        using IncrementalHash fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int? schemaVersion = null;
        for (int index = 0; index < batches.Count; index++)
        {
            QueuedBatch? batch = batches[index];
            if (batch is null || !InventoryChunkCodec.TryRead(batch.Payload, out InventoryChunk? chunk) ||
                chunk!.BatchId != batch.BatchId || chunk.EnqueuedAt != batch.EnqueuedAt ||
                Math.Max(1, chunk.Items.Count) != batch.RecordCount || chunk.Source != source ||
                chunk.Generation != generation || chunk.SnapshotId != snapshotId || chunk.ChunkIndex != index || chunk.ChunkCount != batches.Count ||
                schemaVersion is not null && schemaVersion != chunk.SchemaVersion)
                throw new ArgumentException("Inventory batches do not form the specified generation.", nameof(batches));
            schemaVersion = chunk.SchemaVersion;
            fingerprint.AppendData(SHA256.HashData(batch.Payload));
        }
        return EnqueueManyCoreAsync(batches, owner, new(source, generation, snapshotId, fingerprint.GetHashAndReset(), schemaVersion!.Value), null, token);
    }

    /// <summary>Atomically queues an integrity generation and its durable outstanding marker.</summary>
    public Task<EnqueueResult> EnqueueIntegrityForOwnerAsync(IReadOnlyList<QueuedBatch> batches, AgentSettingsOwner owner,
        Guid scopeId, long scopeRevision, long generation, Guid snapshotId, Guid policySaveToken, long? gapGeneration, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(batches);
        ArgumentNullException.ThrowIfNull(owner);
        if (scopeId.Version != 7 || scopeRevision < 1 || generation < 1 || snapshotId.Version != 7 || policySaveToken.Version != 7 || gapGeneration is <= 0 || batches.Count is < 1 or > IntegrityChunkCodec.MaximumChunks)
            throw new ArgumentException("Invalid integrity generation.");
        using IncrementalHash fingerprint = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        IntegrityChunk? manifest = null;
        for (int index = 0; index < batches.Count; index++)
        {
            QueuedBatch? batch = batches[index];
            if (batch is null || !IntegrityChunkCodec.TryRead(batch.Payload, out IntegrityChunk? chunk) || chunk!.BatchId != batch.BatchId ||
                chunk.EnqueuedAt != batch.EnqueuedAt || Math.Max(1, chunk.Items.Count) != batch.RecordCount || chunk.ScopeId != scopeId ||
                chunk.ScopeRevision != scopeRevision || chunk.Generation != generation || chunk.SnapshotId != snapshotId ||
                chunk.ChunkIndex != index || chunk.ChunkCount != batches.Count)
                throw new ArgumentException("Integrity batches do not form the specified generation.", nameof(batches));
            if (manifest is not null && (chunk.EnqueuedAt != manifest.EnqueuedAt || chunk.ObservedAt != manifest.ObservedAt || chunk.Outcome != manifest.Outcome ||
                chunk.CoverageGap != manifest.CoverageGap || chunk.PartialReason != manifest.PartialReason ||
                chunk.TotalItems != manifest.TotalItems || chunk.TotalBytes != manifest.TotalBytes ||
                !CryptographicOperations.FixedTimeEquals(chunk.Digest, manifest.Digest)))
                throw new ArgumentException("Integrity batch manifests differ.", nameof(batches));
            manifest ??= chunk;
            fingerprint.AppendData(SHA256.HashData(batch.Payload));
        }
        if (gapGeneration is not null && manifest?.CoverageGap != true) throw new ArgumentException("Pending coverage gap must be reported.", nameof(batches));
        return EnqueueManyCoreAsync(batches, owner, null, new(scopeId, scopeRevision, generation, snapshotId, policySaveToken, gapGeneration, fingerprint.GetHashAndReset()), token);
    }

    private async Task<EnqueueResult> EnqueueManyCoreAsync(IReadOnlyList<QueuedBatch> batches, AgentSettingsOwner? owner,
        InventoryQueueMarker? inventory, IntegrityQueueMarker? integrity, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(batches);
        if (batches.Count == 0) throw new ArgumentException("At least one batch is required.", nameof(batches));
        if (batches.Count > MaximumQueuedBatches) throw new ArgumentOutOfRangeException(nameof(batches));
        if (capacityBytes is < 1) throw new InvalidOperationException("Queue capacity must be positive.");
        if (maximumBatches is < 1 or > MaximumQueuedBatches) throw new InvalidOperationException("Queue batch limit is outside the supported range.");
        HashSet<Guid>? ids = new();
        foreach (QueuedBatch? batch in batches)
        {
            if (batch is null || batch.BatchId.Version != 7 || batch.RecordCount is < 1 or > MaximumBatchRecords ||
                batch.Payload is not { Length: > 0 and <= MaximumBatchBytes } || !ids.Add(batch.BatchId))
                throw new ArgumentException("Invalid or duplicate batch.", nameof(batches));
            if (inventory is null && integrity is null && IsReservedSnapshotPayload(batch.Payload))
                throw new ArgumentException("Snapshot batches require their atomic queue operation.", nameof(batches));
        }
        await gate.WaitAsync(token);
        try
        {
            await using IdentityVault.Session session = await vault.AcquireForTransportAsync(token);
            if (owner is not null)
            {
                IdentityState? identity = await session.ReadAsync(token);
                if (owner.AgentId != agentId || identity?.AgentId != agentId ||
                    !string.Equals(identity.Server, owner.Server, StringComparison.Ordinal) ||
                    !string.Equals(owner.StateDirectory, vault.StateDirectory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return EnqueueResult.OwnerChanged;
            }
            if (integrity is not null)
            {
                AgentSavedIntegritySettings? policy = await session.ReadIntegritySettingsAsync(token);
                if (policy is null || policy.AgentId != agentId || !string.Equals(policy.Server, owner!.Server, StringComparison.Ordinal) ||
                    policy.SaveToken != integrity.PolicySaveToken || policy.Snapshot is null || !policy.Snapshot.IsValid() ||
                    !policy.Snapshot.Scopes.Any(x => x.Id == integrity.ScopeId && x.Revision == integrity.ScopeRevision && x.Enabled))
                    return EnqueueResult.IntegrityPolicyChanged;
            }
            AgentQueueCapacity effective = capacityBytes is null || maximumBatches is null
                ? await AgentQueueCapacityStore.ReadEffectiveLockedAsync(session, agentId, token) : AgentQueueCapacity.Default;
            long byteLimit = capacityBytes ?? effective.PayloadBytes;
            int batchLimit = maximumBatches ?? effective.BatchCount;
            using SqliteConnection connection = Open(session.DirectoryPath);
            using SqliteTransaction transaction = connection.BeginTransaction();
            if (inventory is not null)
            {
                EnsureInventoryOutstandingTable(connection, transaction);
                using SqliteCommand outstanding = connection.CreateCommand();
                outstanding.Transaction = transaction;
                outstanding.CommandText = "SELECT source, generation, snapshot_id, fingerprint FROM inventory_outstanding WHERE singleton = 1";
                using SqliteDataReader reader = outstanding.ExecuteReader();
                if (reader.Read())
                    return reader.GetInt32(0) == (int)inventory.Source && reader.GetInt64(1) == inventory.Generation &&
                        string.Equals(reader.GetString(2), inventory.SnapshotId.ToString("D"), StringComparison.Ordinal)
                        ? CryptographicOperations.FixedTimeEquals((byte[])reader[3], inventory.Fingerprint) ? EnqueueResult.AlreadyQueued : EnqueueResult.ConflictingBatch
                        : EnqueueResult.InventoryOutstanding;
            }
            if (integrity is not null)
            {
                EnsureInventoryOutstandingTable(connection, transaction);
                EnsureIntegrityOutstandingTable(connection, transaction);
                using SqliteCommand outstanding = connection.CreateCommand();
                outstanding.Transaction = transaction;
                outstanding.CommandText = "SELECT scope_id, scope_revision, generation, snapshot_id, fingerprint, gap_generation FROM integrity_outstanding WHERE singleton = 1";
                using SqliteDataReader reader = outstanding.ExecuteReader();
                if (reader.Read())
                    return string.Equals(reader.GetString(0), integrity.ScopeId.ToString("D"), StringComparison.Ordinal) &&
                        reader.GetInt64(1) == integrity.ScopeRevision && reader.GetInt64(2) == integrity.Generation &&
                        string.Equals(reader.GetString(3), integrity.SnapshotId.ToString("D"), StringComparison.Ordinal)
                        ? CryptographicOperations.FixedTimeEquals((byte[])reader[4], integrity.Fingerprint) &&
                            (reader.IsDBNull(5) ? integrity.GapGeneration is null : reader.GetInt64(5) == integrity.GapGeneration)
                            ? EnqueueResult.AlreadyQueued : EnqueueResult.ConflictingBatch
                        : EnqueueResult.IntegrityOutstanding;
            }
            long newBytes = 0;
            List<QueuedBatch> pending = new(batches.Count);
            using SqliteCommand existing = connection.CreateCommand();
            existing.Transaction = transaction;
            existing.CommandText = "SELECT created_ticks, record_count, payload FROM batches WHERE batch_id = $id";
            SqliteParameter? id = existing.Parameters.Add("$id", SqliteType.Text);
            foreach (QueuedBatch? batch in batches)
            {
                token.ThrowIfCancellationRequested();
                id.Value = batch.BatchId.ToString("D");
                using SqliteDataReader reader = existing.ExecuteReader();
                if (reader.Read())
                {
                    if (reader.GetInt64(0) != batch.EnqueuedAt.UtcTicks || reader.GetInt32(1) != batch.RecordCount ||
                        !batch.Payload.AsSpan().SequenceEqual((byte[])reader[2])) return EnqueueResult.ConflictingBatch;
                }
                else { pending.Add(batch); newBytes += batch.Payload.Length; }
            }
            if ((inventory is not null || integrity is not null) && pending.Count != batches.Count) return EnqueueResult.ConflictingBatch;
            if (pending.Count == 0) return EnqueueResult.AlreadyQueued;
            // Waiting for queued batches to drain cannot make an oversized sample fit.
            if (newBytes > byteLimit || pending.Count > batchLimit) return EnqueueResult.ExceedsCapacity;
            using (SqliteCommand size = connection.CreateCommand())
            {
                size.Transaction = transaction;
                size.CommandText = "SELECT queued_bytes, queued_count FROM queue_state WHERE singleton = 1";
                using SqliteDataReader reader = size.ExecuteReader();
                if (!reader.Read()) throw new InvalidDataException("Agent queue metadata is missing.");
                if (newBytes > byteLimit - reader.GetInt64(0) || pending.Count > batchLimit - reader.GetInt64(1)) return EnqueueResult.Full;
            }
            using SqliteCommand insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO batches(batch_id, created_ticks, record_count, payload) VALUES ($id, $created, $count, $payload)";
            SqliteParameter? insertId = insert.Parameters.Add("$id", SqliteType.Text);
            SqliteParameter? created = insert.Parameters.Add("$created", SqliteType.Integer);
            SqliteParameter? count = insert.Parameters.Add("$count", SqliteType.Integer);
            SqliteParameter? payload = insert.Parameters.Add("$payload", SqliteType.Blob);
            foreach (QueuedBatch? batch in pending)
            {
                token.ThrowIfCancellationRequested();
                insertId.Value = batch.BatchId.ToString("D");
                created.Value = batch.EnqueuedAt.UtcTicks;
                count.Value = batch.RecordCount;
                payload.Value = batch.Payload;
                insert.ExecuteNonQuery();
            }
            using SqliteCommand update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE queue_state SET queued_bytes = queued_bytes + $bytes, queued_count = queued_count + $count WHERE singleton = 1";
            update.Parameters.AddWithValue("$bytes", newBytes);
            update.Parameters.AddWithValue("$count", pending.Count);
            update.ExecuteNonQuery();
            if (inventory is not null)
            {
                using SqliteCommand insertOutstanding = connection.CreateCommand();
                insertOutstanding.Transaction = transaction;
                insertOutstanding.CommandText = "INSERT INTO inventory_outstanding(singleton, source, generation, snapshot_id, fingerprint) VALUES (1, $source, $generation, $snapshot, $fingerprint)";
                insertOutstanding.Parameters.AddWithValue("$source", (int)inventory.Source);
                insertOutstanding.Parameters.AddWithValue("$generation", inventory.Generation);
                insertOutstanding.Parameters.AddWithValue("$snapshot", inventory.SnapshotId.ToString("D"));
                insertOutstanding.Parameters.Add("$fingerprint", SqliteType.Blob).Value = inventory.Fingerprint;
                insertOutstanding.ExecuteNonQuery();
                using SqliteCommand versionCommand = connection.CreateCommand();
                versionCommand.Transaction = transaction;
                versionCommand.CommandText = "PRAGMA user_version";
                int currentVersion = Convert.ToInt32(versionCommand.ExecuteScalar());
                int requiredVersion = inventory.SchemaVersion == InventoryChunkCodec.WindowsUpdateRelationshipsSchemaVersion ? 10 : inventory.SchemaVersion == InventoryChunkCodec.WindowsUpdateSchemaVersion ? 9 : inventory.SchemaVersion == InventoryChunkCodec.WindowsReleaseSchemaVersion ? 8 : inventory.SchemaVersion == InventoryChunkCodec.DpkgSourceSchemaVersion ? 7 : inventory.Source > InventorySource.HostVolumes ? 5 : 4;
                // A format-7 queue must retain the format-6 integrity tables even when
                // no integrity batch has been queued yet, so missing tables fail closed.
                if (requiredVersion >= 7) EnsureIntegrityOutstandingTable(connection, transaction);
                if (currentVersion < requiredVersion)
                {
                    versionCommand.CommandText = $"PRAGMA user_version = {requiredVersion}";
                    versionCommand.ExecuteNonQuery();
                }
                using SqliteCommand insertMember = connection.CreateCommand();
                insertMember.Transaction = transaction;
                insertMember.CommandText = "INSERT INTO inventory_outstanding_batches(batch_id) VALUES ($id)";
                SqliteParameter? memberId = insertMember.Parameters.Add("$id", SqliteType.Text);
                foreach (QueuedBatch? batch in batches)
                {
                    memberId.Value = batch.BatchId.ToString("D");
                    insertMember.ExecuteNonQuery();
                }
                string? retainedVersionSql = requiredVersion switch
                {
                    7 => "INSERT INTO inventory_retained_v7(batch_id) VALUES ($id)",
                    8 => "INSERT INTO inventory_retained_v8(batch_id) VALUES ($id)",
                    9 => "INSERT INTO inventory_retained_v9(batch_id) VALUES ($id)",
                    10 => "INSERT INTO inventory_retained_v10(batch_id) VALUES ($id)",
                    _ => null
                };
                if (retainedVersionSql is not null)
                {
                    insertMember.CommandText = retainedVersionSql;
                    foreach (QueuedBatch? batch in batches) { memberId.Value = batch.BatchId.ToString("D"); insertMember.ExecuteNonQuery(); }
                }
            }
            if (integrity is not null)
            {
                using SqliteCommand command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "INSERT INTO integrity_outstanding(singleton, scope_id, scope_revision, generation, snapshot_id, gap_generation, fingerprint) VALUES (1, $scope, $revision, $generation, $snapshot, $gap, $fingerprint)";
                command.Parameters.AddWithValue("$scope", integrity.ScopeId.ToString("D"));
                command.Parameters.AddWithValue("$revision", integrity.ScopeRevision);
                command.Parameters.AddWithValue("$generation", integrity.Generation);
                command.Parameters.AddWithValue("$snapshot", integrity.SnapshotId.ToString("D"));
                command.Parameters.AddWithValue("$gap", (object?)integrity.GapGeneration ?? DBNull.Value);
                command.Parameters.Add("$fingerprint", SqliteType.Blob).Value = integrity.Fingerprint;
                command.ExecuteNonQuery();
                command.Parameters.Clear();
                command.CommandText = "INSERT INTO integrity_outstanding_batches(batch_id) VALUES ($id)";
                SqliteParameter? member = command.Parameters.Add("$id", SqliteType.Text);
                foreach (QueuedBatch? batch in batches) { member.Value = batch.BatchId.ToString("D"); command.ExecuteNonQuery(); }
                command.CommandText = "PRAGMA user_version";
                command.Parameters.Clear();
                if (Convert.ToInt32(command.ExecuteScalar()) < 6) { command.CommandText = "PRAGMA user_version = 6"; command.ExecuteNonQuery(); }
            }
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return EnqueueResult.Queued;
        }
        finally { gate.Release(); }
    }

    /// <summary>Persist a batch before sending it. Keep payload unchanged until the call completes. A full queue rejects the batch for backpressure.</summary>
    public async Task<EnqueueResult> EnqueueAsync(Guid batchId, DateTimeOffset enqueuedAt, int recordCount,
        ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        if (batchId.Version != 7) throw new ArgumentException("A version 7 batch ID is required.", nameof(batchId));
        if (recordCount is < 1 or > MaximumBatchRecords) throw new ArgumentOutOfRangeException(nameof(recordCount));
        if (payload.Length is < 1 or > MaximumBatchBytes) throw new ArgumentOutOfRangeException(nameof(payload));
        if (IsReservedSnapshotPayload(payload.Span)) throw new ArgumentException("Snapshot batches require their atomic queue operation.", nameof(payload));
        if (capacityBytes is < 1) throw new InvalidOperationException("Queue capacity must be positive.");
        if (maximumBatches is < 1 or > MaximumQueuedBatches) throw new InvalidOperationException("Queue batch limit is outside the supported range.");
        await gate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            await using IdentityVault.Session session = await vault.AcquireForTransportAsync(token);
            token.ThrowIfCancellationRequested();
            AgentQueueCapacity effective = capacityBytes is null || maximumBatches is null
                ? await AgentQueueCapacityStore.ReadEffectiveLockedAsync(session, agentId, token) : AgentQueueCapacity.Default;
            long byteLimit = capacityBytes ?? effective.PayloadBytes;
            int batchLimit = maximumBatches ?? effective.BatchCount;
            using SqliteConnection connection = Open(session.DirectoryPath);
            using SqliteTransaction transaction = connection.BeginTransaction();
            using (SqliteCommand existing = connection.CreateCommand())
            {
                existing.Transaction = transaction;
                existing.CommandText = "SELECT created_ticks, record_count, payload FROM batches WHERE batch_id = $id";
                existing.Parameters.AddWithValue("$id", batchId.ToString("D"));
                using SqliteDataReader reader = existing.ExecuteReader();
                if (reader.Read())
                {
                    bool same = reader.GetInt64(0) == enqueuedAt.UtcTicks && reader.GetInt32(1) == recordCount &&
                        payload.Span.SequenceEqual((byte[])reader[2]);
                    return same ? EnqueueResult.AlreadyQueued : EnqueueResult.ConflictingBatch;
                }
            }
            using (SqliteCommand size = connection.CreateCommand())
            {
                size.Transaction = transaction;
                size.CommandText = "SELECT queued_bytes, queued_count FROM queue_state WHERE singleton = 1";
                using SqliteDataReader reader = size.ExecuteReader();
                if (!reader.Read()) throw new InvalidDataException("Agent queue metadata is missing.");
                if (payload.Length > byteLimit - reader.GetInt64(0) || reader.GetInt64(1) >= batchLimit) return EnqueueResult.Full;
            }
            using (SqliteCommand insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO batches(batch_id, created_ticks, record_count, payload) VALUES ($id, $created, $count, $payload); UPDATE queue_state SET queued_bytes = queued_bytes + $bytes, queued_count = queued_count + 1 WHERE singleton = 1";
                insert.Parameters.AddWithValue("$id", batchId.ToString("D"));
                insert.Parameters.AddWithValue("$created", enqueuedAt.UtcTicks);
                insert.Parameters.AddWithValue("$count", recordCount);
                insert.Parameters.AddWithValue("$bytes", payload.Length);
                insert.Parameters.Add("$payload", SqliteType.Blob).Value = payload.ToArray();
                insert.ExecuteNonQuery();
            }
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return EnqueueResult.Queued;
        }
        finally { gate.Release(); }
    }

    /// <summary>Read the oldest unacknowledged batch. Repeated reads return the same ID and bytes.</summary>
    public async Task<QueuedBatch?> PeekAsync(CancellationToken token, int? skipSchemaVersion = null, int? skipSecondSchemaVersion = null, int? skipThirdSchemaVersion = null)
    {
        await gate.WaitAsync(token);
        try
        {
            await using IdentityVault.Session session = await vault.AcquireForTransportAsync(token);
            token.ThrowIfCancellationRequested();
            using SqliteConnection connection = Open(session.DirectoryPath);
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = skipSchemaVersion is null && skipSecondSchemaVersion is null && skipThirdSchemaVersion is null
                ? "SELECT batch_id, created_ticks, record_count, payload FROM batches WHERE rejection IS NULL ORDER BY ordinal LIMIT 1"
                : """
                  SELECT batch_id, created_ticks, record_count, payload FROM batches
                  WHERE rejection IS NULL AND CASE WHEN json_valid(CAST(payload AS TEXT))
                      THEN COALESCE(json_extract(CAST(payload AS TEXT), '$.schemaVersion'), -1) ELSE -1 END NOT IN ($schema, $other, $third)
                  ORDER BY ordinal LIMIT 1
                  """;
            if (skipSchemaVersion is not null || skipSecondSchemaVersion is not null || skipThirdSchemaVersion is not null)
            {
                command.Parameters.AddWithValue("$schema", skipSchemaVersion ?? -999);
                command.Parameters.AddWithValue("$other", skipSecondSchemaVersion ?? -999);
                command.Parameters.AddWithValue("$third", skipThirdSchemaVersion ?? -999);
            }
            using SqliteDataReader reader = command.ExecuteReader();
            return reader.Read() ? new QueuedBatch(Guid.Parse(reader.GetString(0)), new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero),
                reader.GetInt32(2), (byte[])reader[3]) : null;
        }
        finally { gate.Release(); }
    }

    /// <summary>Checks whether an owner's batch is already queued, including quarantined batches.</summary>
    public async Task<bool> ContainsForOwnerAsync(Guid batchId, AgentSettingsOwner owner, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            await using IdentityVault.Session session = await vault.AcquireForTransportAsync(token);
            IdentityState? identity = await session.ReadAsync(token);
            if (identity?.AgentId != owner.AgentId || owner.AgentId != agentId ||
                !string.Equals(identity.Server, owner.Server, StringComparison.Ordinal) ||
                !string.Equals(owner.StateDirectory, vault.StateDirectory, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
            using SqliteConnection connection = Open(session.DirectoryPath);
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM batches WHERE batch_id = $id LIMIT 1";
            command.Parameters.AddWithValue("$id", batchId.ToString("D"));
            return command.ExecuteScalar() is not null;
        }
        finally { gate.Release(); }
    }

    // An older Agent can classify a newer baseline or YARA payload as invalid. Restore only
    // payloads that this version can fully validate, leaving other rejections intact.
    internal async Task RestoreBaselineAfterUpgradeAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            await using IdentityVault.Session session = await vault.AcquireForTransportAsync(token);
            using SqliteConnection connection = Open(session.DirectoryPath);
            using SqliteTransaction transaction = connection.BeginTransaction();
            using SqliteCommand query = connection.CreateCommand();
            query.Transaction = transaction;
            query.CommandText = """
                SELECT batch_id, created_ticks, record_count, payload FROM batches
                WHERE rejection = $reason AND CASE WHEN json_valid(CAST(payload AS TEXT))
                    THEN json_extract(CAST(payload AS TEXT), '$.schemaVersion') ELSE NULL END IN ($schema, $yara, $yaraStart)
                """;
            query.Parameters.AddWithValue("$reason", (int)QueueRejection.InvalidLocalBatch);
            query.Parameters.AddWithValue("$schema", Vigiloom.Contracts.Agent.Baseline.BaselineBatchCodec.SchemaVersion);
            query.Parameters.AddWithValue("$yara", Vigiloom.Contracts.Agent.Security.YaraResultBatchCodec.SchemaVersion);
            query.Parameters.AddWithValue("$yaraStart", Vigiloom.Contracts.Agent.Security.YaraStartBatchCodec.SchemaVersion);
            List<string> restored = new();
            using (SqliteDataReader reader = query.ExecuteReader())
                while (reader.Read())
                {
                    token.ThrowIfCancellationRequested();
                    QueuedBatch pending = new(Guid.Parse(reader.GetString(0)), new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero),
                        reader.GetInt32(2), (byte[])reader[3]);
                    if (AgentBatchClient.MatchesQueueEntry(pending, out int schema) &&
                        schema is Vigiloom.Contracts.Agent.Baseline.BaselineBatchCodec.SchemaVersion or Vigiloom.Contracts.Agent.Security.YaraResultBatchCodec.SchemaVersion or Vigiloom.Contracts.Agent.Security.YaraStartBatchCodec.SchemaVersion)
                        restored.Add(pending.BatchId.ToString("D"));
                }
            using SqliteCommand update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE batches SET rejection = NULL WHERE batch_id = $id AND rejection = $reason";
            SqliteParameter? id = update.Parameters.Add("$id", SqliteType.Text);
            update.Parameters.AddWithValue("$reason", (int)QueueRejection.InvalidLocalBatch);
            foreach (string? batch in restored) { token.ThrowIfCancellationRequested(); id.Value = batch; update.ExecuteNonQuery(); }
            token.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        finally { gate.Release(); }
    }

    /// <summary>Retain a permanently rejected batch for diagnosis without blocking newer batches.</summary>
    public async Task<bool> QuarantineAsync(Guid batchId, QueueRejection rejection, CancellationToken token)
    {
        if (!Enum.IsDefined(rejection)) throw new ArgumentOutOfRangeException(nameof(rejection));
        await gate.WaitAsync(token);
        try
        {
            await using IdentityVault.Session session = await vault.AcquireForTransportAsync(token);
            token.ThrowIfCancellationRequested();
            using SqliteConnection connection = Open(session.DirectoryPath);
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "UPDATE batches SET rejection = $reason WHERE batch_id = $id AND rejection IS NULL";
            command.Parameters.AddWithValue("$id", batchId.ToString("D"));
            command.Parameters.AddWithValue("$reason", (int)rejection);
            return command.ExecuteNonQuery() == 1;
        }
        finally { gate.Release(); }
    }

    /// <summary>Return queue pressure including quarantined data, which still consumes capacity.</summary>
    public async Task<QueueStatus> GetStatusAsync(CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            await using IdentityVault.Session session = await vault.AcquireForTransportAsync(token);
            token.ThrowIfCancellationRequested();
            return ReadStatusLocked(session);
        }
        finally { gate.Release(); }
    }

    // The caller must hold the identity lease. This permits a heartbeat to obtain
    // its sequence and queue snapshot under the same cross-process lock.
    internal QueueStatus ReadStatusLocked(IdentityVault.Session session) => ReadDiagnosticsLocked(session).Status;

    // Only terminal Expired rejections are disposable. Keep a day for diagnosis and
    // release capacity in bounded transactions without touching unacknowledged work.
    private static (int Count, long Bytes) ReleaseExpired(SqliteConnection connection, DateTimeOffset now)
    {
        using SqliteTransaction transaction = connection.BeginTransaction();
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM batches WHERE ordinal IN (
                SELECT ordinal FROM batches WHERE rejection = $expired AND created_ticks < $cutoff ORDER BY ordinal LIMIT 256
            ) RETURNING length(payload)
            """;
        command.Parameters.AddWithValue("$expired", (int)QueueRejection.Expired);
        command.Parameters.AddWithValue("$cutoff", now.AddDays(-1).UtcTicks);
        long bytes = 0;
        int count = 0;
        using (SqliteDataReader reader = command.ExecuteReader())
            while (reader.Read()) { bytes += reader.GetInt64(0); count++; }
        if (count == 0) return default;
        command.CommandText = """
            UPDATE queue_state SET queued_bytes = queued_bytes - $bytes, queued_count = queued_count - $count
            WHERE singleton = 1 AND queued_bytes >= $bytes AND queued_count >= $count
            """;
        command.Parameters.AddWithValue("$bytes", bytes);
        command.Parameters.AddWithValue("$count", count);
        if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("Inconsistent Agent queue counters.");
        CleanupRetainedInventoryAndRestoreVersion(connection, transaction);
        transaction.Commit();
        return (count, bytes);
    }

    internal (QueueStatus Status, AgentQuarantineBreakdown Quarantine) ReadDiagnosticsLocked(IdentityVault.Session session, DateTimeOffset? pruneAt = null)
    {
        using SqliteConnection connection = Open(session.DirectoryPath);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT q.queued_bytes, q.queued_count, COUNT(b.rejection),
                COALESCE(SUM(CASE WHEN b.rejection = 1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN b.rejection = 2 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN b.rejection = 3 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN b.rejection = 4 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN b.rejection = 5 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN b.rejection = 6 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN b.rejection IS NOT NULL AND b.rejection NOT BETWEEN 1 AND 6 THEN 1 ELSE 0 END), 0)
            FROM queue_state AS q LEFT JOIN batches AS b ON b.rejection IS NOT NULL
            WHERE q.singleton = 1 GROUP BY q.queued_bytes, q.queued_count
            """;
        using SqliteDataReader reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidDataException("Agent queue metadata is missing.");
        QueueStatus status = new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
        AgentQuarantineBreakdown breakdown = new(reader.GetInt64(3), reader.GetInt64(4), reader.GetInt64(5),
            reader.GetInt64(6), reader.GetInt64(7), reader.GetInt64(8), reader.GetInt64(9));
        if (pruneAt is { } now && breakdown.Expired > 0)
        {
            reader.Close();
            (int count, long bytes) = ReleaseExpired(connection, now);
            status = new(status.TotalBytes - bytes, status.TotalBatches - count, status.QuarantinedBatches - count);
            breakdown = breakdown with { Expired = breakdown.Expired - count };
        }
        return (status, breakdown);
    }

    /// <summary>Remove only a batch whose successful central commit has been acknowledged.</summary>
    public async Task<bool> AcknowledgeAsync(Guid batchId, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            await using IdentityVault.Session session = await vault.AcquireForTransportAsync(token);
            token.ThrowIfCancellationRequested();
            using SqliteConnection connection = Open(session.DirectoryPath);
            using SqliteTransaction transaction = connection.BeginTransaction();
            using SqliteCommand command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "DELETE FROM batches WHERE batch_id = $id RETURNING length(payload)";
            command.Parameters.AddWithValue("$id", batchId.ToString("D"));
            if (command.ExecuteScalar() is not long bytes) return false;
            command.CommandText = "UPDATE queue_state SET queued_bytes = queued_bytes - $bytes, queued_count = queued_count - 1 WHERE singleton = 1";
            command.Parameters.AddWithValue("$bytes", bytes);
            command.ExecuteNonQuery();
            CleanupRetainedInventoryAndRestoreVersion(connection, transaction);
            token.ThrowIfCancellationRequested();
            transaction.Commit();
            return true;
        }
        finally { gate.Release(); }
    }

    private SqliteConnection Open(string directory)
    {
        if (agentId.Version != 7) throw new ArgumentException("A version 7 Agent ID is required.", nameof(agentId));
        SqliteConnection connection = new(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "transport.db"),
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version";
            long version = (long)command.ExecuteScalar()!;
            if (version is not (0 or 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10)) throw new InvalidDataException("The Agent transport database format is not supported by this version.");
            if (version is 4 or 5 or 6 or 7 or 8 or 9 or 10)
            {
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('inventory_outstanding', 'inventory_outstanding_batches', 'inventory_retained_batches')";
                if (Convert.ToInt64(command.ExecuteScalar()) != 3) throw new InvalidDataException("The Agent inventory queue format is incomplete.");
            }
            if (version is 5 or 6 or 7 or 8 or 9 or 10)
            {
                command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'inventory_retained_v5')";
                if (Convert.ToInt32(command.ExecuteScalar()) != 1) throw new InvalidDataException("The Agent inventory version fence is incomplete.");
            }
            if (version is 6 or 7 or 8 or 9 or 10)
            {
                command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('integrity_outstanding', 'integrity_outstanding_batches', 'integrity_retained_v6', 'integrity_generations', 'integrity_gap_state')";
                if (Convert.ToInt64(command.ExecuteScalar()) != 5) throw new InvalidDataException("The Agent integrity queue format is incomplete.");
            }
            if (version is 7 or 8 or 9 or 10)
            {
                command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'inventory_retained_v7')";
                if (Convert.ToInt32(command.ExecuteScalar()) != 1) throw new InvalidDataException("The Agent dpkg inventory version fence is incomplete.");
            }
            if (version is 8 or 9 or 10)
            {
                command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'inventory_retained_v8')";
                if (Convert.ToInt32(command.ExecuteScalar()) != 1) throw new InvalidDataException("The Agent Windows inventory version fence is incomplete.");
            }
            if (version is 9 or 10)
            {
                command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'inventory_retained_v9')";
                if (Convert.ToInt32(command.ExecuteScalar()) != 1) throw new InvalidDataException("The Agent update inventory version fence is incomplete.");
            }
            if (version == 10)
            {
                command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = 'inventory_retained_v10')";
                if (Convert.ToInt32(command.ExecuteScalar()) != 1) throw new InvalidDataException("The Agent update relationship inventory version fence is incomplete.");
            }
            if (version is 1 or 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 10)
            {
                command.CommandText = "SELECT agent_id FROM queue_state WHERE singleton = 1";
                if (!string.Equals(command.ExecuteScalar() as string, agentId.ToString("D"), StringComparison.Ordinal))
                    throw new InvalidOperationException("The pending transport queue belongs to a different Agent identity.");
            }
            // The queue has one writer protected by the identity lease; rollback journaling
            // avoids retaining WAL files and FULL requests a durable transaction commit.
            command.CommandText = "PRAGMA journal_mode = DELETE; PRAGMA synchronous = FULL";
            command.ExecuteNonQuery();
            if (version == 0)
            {
                using SqliteTransaction transaction = connection.BeginTransaction();
                command.Transaction = transaction;
                command.CommandText = "CREATE TABLE queue_state (singleton INTEGER PRIMARY KEY CHECK(singleton = 1), agent_id TEXT NOT NULL, queued_bytes INTEGER NOT NULL, queued_count INTEGER NOT NULL); INSERT INTO queue_state(singleton, agent_id, queued_bytes, queued_count) VALUES (1, $owner, 0, 0); CREATE TABLE batches (ordinal INTEGER PRIMARY KEY AUTOINCREMENT, batch_id TEXT NOT NULL UNIQUE, created_ticks INTEGER NOT NULL, record_count INTEGER NOT NULL, payload BLOB NOT NULL, rejection INTEGER NULL); PRAGMA user_version = 2";
                command.Parameters.AddWithValue("$owner", agentId.ToString("D"));
                command.ExecuteNonQuery();
                transaction.Commit();
            }
            else if (version == 1)
            {
                using SqliteTransaction transaction = connection.BeginTransaction();
                command.Transaction = transaction;
                command.CommandText = "ALTER TABLE batches ADD COLUMN rejection INTEGER NULL; PRAGMA user_version = 2";
                command.ExecuteNonQuery();
                transaction.Commit();
            }
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    private static bool IsReservedSnapshotPayload(ReadOnlySpan<byte> payload)
    {
        try
        {
            Utf8JsonReader reader = new(payload, new JsonReaderOptions { MaxDepth = 8 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return false;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) return false;
                bool isVersion = reader.ValueTextEquals("schemaVersion"u8);
                if (!reader.Read()) return false;
                if (isVersion)
                {
                    if (reader.TokenType == JsonTokenType.Number) return reader.TryGetInt32(out int version) && version is InventoryChunkCodec.SchemaVersion or InventoryChunkCodec.ProcessSchemaVersion or InventoryChunkCodec.DpkgSourceSchemaVersion or InventoryChunkCodec.WindowsReleaseSchemaVersion or InventoryChunkCodec.WindowsUpdateSchemaVersion or InventoryChunkCodec.WindowsUpdateRelationshipsSchemaVersion or IntegrityChunkCodec.SchemaVersion;
                    return reader.TokenType == JsonTokenType.String &&
                        int.TryParse(reader.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed is InventoryChunkCodec.SchemaVersion or InventoryChunkCodec.ProcessSchemaVersion or InventoryChunkCodec.DpkgSourceSchemaVersion or InventoryChunkCodec.WindowsReleaseSchemaVersion or InventoryChunkCodec.WindowsUpdateSchemaVersion or InventoryChunkCodec.WindowsUpdateRelationshipsSchemaVersion or IntegrityChunkCodec.SchemaVersion;
                }
                reader.Skip();
            }
        }
        catch (JsonException) { }
        return false;
    }
}

public enum EnqueueResult { Queued, AlreadyQueued, ConflictingBatch, Full, OwnerChanged, ExceedsCapacity, InventoryOutstanding, IntegrityOutstanding, IntegrityPolicyChanged }
public enum QueueRejection { InvalidLocalBatch = 1, BadRequest = 2, Conflict = 3, PayloadTooLarge = 4, UnsupportedMediaType = 5, Expired = 6 }
public sealed record QueuedBatch(Guid BatchId, DateTimeOffset EnqueuedAt, int RecordCount, byte[] Payload);
public readonly record struct QueueStatus(long TotalBytes, long TotalBatches, long QuarantinedBatches);
