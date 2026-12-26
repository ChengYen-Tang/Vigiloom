using System.Buffers.Binary;
using System.Data;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Resources;
using Vigiloom.Network.Domain;
using Vigiloom.Network.Persistence;
using Vigiloom.Network.Application.PingHistory;

namespace Vigiloom.Network.Application;

public sealed record PingLease(Guid DeviceId, string Target, byte[] DeviceVersion, long Generation);

public sealed class PingStore(IDbContextFactory<NetworkDbContext> contexts, IDevicePingSource devices, TimeProvider clock,
    IEnumerable<IPingTransitionSink>? transitionSinks = null) : IPingStatusReader
{
    public Task<string?> ReconcileAsync(PingSettingsSnapshot settings, CancellationToken token, string? revision = null) =>
        devices.ReadCatalogAsync(revision, (catalog, cancellation) => ApplyCatalogAsync(catalog, settings, cancellation), token);

    private async Task<bool> ApplyCatalogAsync(IAsyncEnumerable<PingDeviceSnapshot> catalog, PingSettingsSnapshot settings, CancellationToken token)
    {
        List<PingDeviceSnapshot> batch = new(250);
        bool applied = true;
        await foreach (PingDeviceSnapshot device in catalog.WithCancellation(token))
        {
            batch.Add(device);
            if (batch.Count == 250)
            {
                applied &= await ReconcileBatchAsync(batch, settings, token);
                batch.Clear();
            }
        }
        if (batch.Count != 0) applied &= await ReconcileBatchAsync(batch, settings, token);
        return applied;
    }

    public async Task RefreshDeviceAsync(Guid deviceId, byte[] version, PingSettingsSnapshot settings, CancellationToken token)
    {
        await foreach (PingDeviceSnapshot device in devices.ReadEnabledAsync(token, deviceId))
        {
            await ReconcileBatchAsync([device], settings, token, retryConflicts: true);
            return;
        }
        await DisableDeviceAsync(deviceId, version, token);
    }

    private async Task DisableDeviceAsync(Guid deviceId, byte[] version, CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        List<PingTargetState> targets = await db.PingTargets.Where(item => item.DeviceId == deviceId && item.Enabled).ToListAsync(token);
        if (targets.Count == 0) return;
        DateTimeOffset now = clock.GetUtcNow();
        DeviceMonitoringContext? context = null;
        foreach (PingTargetState? state in targets)
        {
            if (state.DeviceVersion.AsSpan().SequenceCompareTo(version) > 0) continue;
            Reachability previous = state.State;
            state.DeviceVersion = version; state.Enabled = false; state.Generation++; state.LeaseUntil = null; state.State = Reachability.Unknown;
            if (previous == Reachability.Unknown) continue;
            db.PingStateEvents.Add(new PingStateEvent { DeviceId = state.DeviceId, Target = state.Target, Generation = state.Generation,
                OccurredAt = now, Previous = previous, Current = Reachability.Unknown });
            if (transitionSinks is null || !transitionSinks.Any()) continue;
            context ??= await devices.GetContextAsync(deviceId, token);
            PingTransition transition = new(deviceId, state.Target, state.Generation, now, previous, Reachability.Unknown, context, state.LastTransitionGeneration);
            foreach (IPingTransitionSink? sink in transitionSinks)
                await sink.RecordAsync(transition, db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
            state.LastTransitionGeneration = state.Generation;
        }
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    private async Task<bool> ReconcileBatchAsync(List<PingDeviceSnapshot> batch, PingSettingsSnapshot settings, CancellationToken token, bool retryConflicts = false)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        Guid[] ids = batch.Select(x => x.Id).ToArray();
        string[] targets = batch.SelectMany(x => x.Targets).Distinct(StringComparer.Ordinal).ToArray();
        List<PingTargetState> existing = await db.PingTargets.Where(x => ids.Contains(x.DeviceId) && (x.Enabled || targets.Contains(x.Target))).ToListAsync(token);
        Dictionary<(Guid DeviceId, string Target), PingTargetState>? lookup = existing.ToDictionary(x => (x.DeviceId, x.Target));
        ILookup<Guid, PingTargetState> byDevice = existing.ToLookup(x => x.DeviceId);
        DateTimeOffset now = clock.GetUtcNow();
        List<(PingTargetState State, Reachability Previous)> unknown = new();
        foreach (PingDeviceSnapshot? device in batch)
        {
            foreach (string? target in device.Targets)
            {
                if (!lookup.TryGetValue((device.Id, target), out PingTargetState? state))
                {
                    db.PingTargets.Add(new PingTargetState { DeviceId = device.Id, Target = target, DeviceVersion = device.Version,
                        AdapterId = device.AdapterIds?.GetValueOrDefault(target),
                        Enabled = true, DueAt = now.AddSeconds(Spread(device.Id, target, settings.IntervalSeconds)) });
                }
                else if (state.DeviceVersion.AsSpan().SequenceCompareTo(device.Version) <= 0 &&
                    (!state.Enabled || !state.DeviceVersion.AsSpan().SequenceEqual(device.Version)))
                {
                    if (state.State != Reachability.Unknown) unknown.Add((state, state.State));
                    state.AdapterId = device.AdapterIds?.GetValueOrDefault(target);
                    state.DeviceVersion = device.Version; state.Enabled = true; state.Generation++;
                    state.LeaseUntil = null; state.DueAt = now; state.State = Reachability.Unknown;
                    state.Successes = state.Failures = 0; state.MeasuredAt = null; state.Outcome = null;
                    state.LatencyMilliseconds = null; state.ResolvedAddress = null;
                }
            }
            foreach (PingTargetState? obsolete in byDevice[device.Id].Where(x => x.Enabled && x.DeviceVersion.AsSpan().SequenceCompareTo(device.Version) <= 0 && !device.Targets.Contains(x.Target, StringComparer.Ordinal)))
            {
                if (obsolete.State != Reachability.Unknown) unknown.Add((obsolete, obsolete.State));
                obsolete.DeviceVersion = device.Version; obsolete.Enabled = false; obsolete.Generation++; obsolete.LeaseUntil = null;
                obsolete.State = Reachability.Unknown;
            }
        }
        if (!db.ChangeTracker.HasChanges()) return true;
        try
        {
            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
            // A Resources snapshot may have been read before permanent deletion.
            // Only new rows could recreate a target; updates already use optimistic concurrency.
            EntityEntry<PingTargetState>[] additions = db.ChangeTracker.Entries<PingTargetState>()
                .Where(entry => entry.State == EntityState.Added).ToArray();
            if (additions.Length > 0)
            {
                Guid[] newDevices = additions.Select(entry => entry.Entity.DeviceId).Distinct().ToArray();
                Guid[] deletedIds = await db.Database.SqlQuery<Guid>($"""
                    SELECT d.DeviceId AS [Value] FROM OPENJSON({JsonSerializer.Serialize(newDevices)})
                    WITH (Id uniqueidentifier '$') ids JOIN network.DeletedPingDevices d WITH (HOLDLOCK) ON d.DeviceId=ids.Id
                    """).ToArrayAsync(token);
                if (deletedIds.Length > 0)
                {
                    HashSet<Guid> deleted = deletedIds.ToHashSet();
                    foreach (EntityEntry<PingTargetState> entry in db.ChangeTracker.Entries<PingTargetState>().ToArray())
                        if (deleted.Contains(entry.Entity.DeviceId)) entry.State = EntityState.Detached;
                    unknown.RemoveAll(item => deleted.Contains(item.State.DeviceId));
                }
                await IgnoreConcurrentInsertsAsync(db, additions, token);
            }
            foreach ((PingTargetState state, Reachability previous) in unknown)
            {
                db.PingStateEvents.Add(new PingStateEvent { DeviceId = state.DeviceId, Target = state.Target, Generation = state.Generation,
                    OccurredAt = now, Previous = previous, Current = Reachability.Unknown });
                if (transitionSinks is not null && transitionSinks.Any())
                {
                    DeviceMonitoringContext context = await devices.GetContextAsync(state.DeviceId, token);
                    PingTransition transition = new(state.DeviceId, state.Target, state.Generation, now, previous, Reachability.Unknown, context, state.LastTransitionGeneration);
                    foreach (IPingTransitionSink? sink in transitionSinks)
                        await sink.RecordAsync(transition, db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
                    state.LastTransitionGeneration = state.Generation;
                }
            }
            await db.SaveChangesAsync(token);
            await transaction.CommitAsync(token);
            return true;
        }
        catch (DbUpdateConcurrencyException) when (!retryConflicts) { return false; }
        catch (DbUpdateException ex) when (!retryConflicts && ex.InnerException is SqlException { Number: 2601 or 2627 }) { return false; }
    }

    private static async Task IgnoreConcurrentInsertsAsync(NetworkDbContext db, EntityEntry<PingTargetState>[] additions, CancellationToken token)
    {
        EntityEntry<PingTargetState>[] pending = additions.Where(entry => entry.State == EntityState.Added).ToArray();
        if (pending.Length == 0) return;

        // Keep sought keys and gaps locked until SaveChanges. Acquire these locks after the
        // deletion fence, in the same order as permanent device deletion.
        string keys = JsonSerializer.Serialize(pending.Select(entry => new { entry.Entity.DeviceId, entry.Entity.Target }));
        ConcurrentTarget[] existing = await db.Database.SqlQuery<ConcurrentTarget>($"""
            SELECT proposed.DeviceId, proposed.Target, currentTarget.DeviceVersion, currentTarget.Enabled
            FROM OPENJSON({keys}) WITH (DeviceId uniqueidentifier, Target nvarchar(253)) AS proposed
            INNER JOIN network.PingTargets AS currentTarget WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
                ON currentTarget.DeviceId = proposed.DeviceId AND currentTarget.Target = proposed.Target
            """).ToArrayAsync(token);
        if (existing.Length == 0) return;

        Dictionary<(Guid, string), EntityEntry<PingTargetState>> byKey = pending.ToDictionary(entry => (entry.Entity.DeviceId, entry.Entity.Target));
        foreach (ConcurrentTarget inserted in existing)
        {
            EntityEntry<PingTargetState> entry = byKey[(inserted.DeviceId, inserted.Target)];
            int versionOrder = inserted.DeviceVersion.AsSpan().SequenceCompareTo(entry.Entity.DeviceVersion);
            if (versionOrder < 0 || (versionOrder == 0 && !inserted.Enabled))
                throw new DbUpdateConcurrencyException("The Ping target needs reconciliation against its current state.");

            // A concurrent writer has already applied this or a newer device version.
            entry.State = EntityState.Detached;
        }
    }

    private sealed record ConcurrentTarget(Guid DeviceId, string Target, byte[] DeviceVersion, bool Enabled);

    internal async Task DeleteDeviceAsync(Guid deviceId, CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        await db.Database.ExecuteSqlAsync($"""
            IF NOT EXISTS (SELECT 1 FROM network.DeletedPingDevices WITH (UPDLOCK,HOLDLOCK) WHERE DeviceId={deviceId})
                INSERT network.DeletedPingDevices(DeviceId) VALUES ({deviceId});
            DELETE FROM network.PingTargets WHERE DeviceId={deviceId};
            DELETE FROM network.PingSamples WHERE DeviceId={deviceId};
            DELETE FROM network.PingRollups WHERE DeviceId={deviceId};
            DELETE FROM network.PingStateEvents WHERE DeviceId={deviceId};
            """, token);
        await transaction.CommitAsync(token);
    }

    public Task<IReadOnlyList<PingLease>> ClaimAsync(PingSettingsSnapshot settings, CancellationToken token) =>
        ClaimAsync(settings, settings.MaxConcurrency, null, token);

    public async Task<DateTimeOffset> ClaimCutoffAsync(CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        await db.Database.OpenConnectionAsync(token);
        return await DatabaseNowAsync(db, token);
    }

    public async Task<IReadOnlyList<PingLease>> ClaimAsync(PingSettingsSnapshot settings, int count, DateTimeOffset? dueBefore, CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        await db.Database.OpenConnectionAsync(token);
        try
        {
            await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                ;WITH due AS
                (
                    SELECT TOP (@count) * FROM network.PingTargets WITH (UPDLOCK, READPAST, READCOMMITTEDLOCK)
                    WHERE Enabled = 1 AND DueAt <= TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
                      AND (@dueBefore IS NULL OR DueAt <= @dueBefore)
                      AND (LeaseUntil IS NULL OR LeaseUntil <= TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'))
                    ORDER BY DueAt, DeviceId, Target
                )
                UPDATE due SET Generation = Generation + 1,
                    LeaseUntil = DATEADD(second, @lease, TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'))
                OUTPUT inserted.DeviceId, inserted.Target, inserted.DeviceVersion, inserted.Generation
                """;
            Add(command, "@count", SqlDbType.Int, count);
            Add(command, "@dueBefore", SqlDbType.DateTimeOffset, dueBefore is { } cutoff ? cutoff : DBNull.Value);
            Add(command, "@lease", SqlDbType.Int, 2 * settings.TimeoutSeconds + 30);
            List<PingLease> leases = new(count);
            await using System.Data.Common.DbDataReader reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) leases.Add(new(reader.GetGuid(0), reader.GetString(1), (byte[])reader.GetValue(2), reader.GetInt64(3)));
            return leases;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    public async Task<bool> IsCurrentAsync(PingLease lease, CancellationToken token)
    {
        await using (NetworkDbContext db = await contexts.CreateDbContextAsync(token))
        {
            if (!await db.PingTargets.FromSql($"SELECT * FROM [network].[PingTargets] WHERE [DeviceId] = {lease.DeviceId} AND [Target] = {lease.Target} AND [Generation] = {lease.Generation} AND [Enabled] = 1 AND [LeaseUntil] > TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')").AsNoTracking().AnyAsync(token)) return false;
        }
        return await devices.IsCurrentAsync(lease.DeviceId, lease.DeviceVersion, lease.Target, token);
    }

    internal async Task<bool[]> GetCurrentAsync(IReadOnlyList<PingLease> leases, CancellationToken token)
    {
        if (leases.Count == 0) return [];
        if (leases.Count == 1) return [await IsCurrentAsync(leases[0], token)];

        string payload = JsonSerializer.Serialize(leases.Select(lease => new { lease.DeviceId, lease.Target, lease.Generation }));
        int[] held;
        await using (NetworkDbContext db = await contexts.CreateDbContextAsync(token))
        {
            held = await db.Database.SqlQuery<int>($"""
                SELECT CONVERT(int, entry.[key]) AS [Value]
                FROM OPENJSON({payload}) AS entry
                CROSS APPLY OPENJSON(entry.[value])
                    WITH (DeviceId uniqueidentifier, Target nvarchar(253), Generation bigint) AS claim
                -- Nested OPENJSON can overestimate this small batch and scan unrelated locked targets.
                INNER JOIN network.PingTargets AS state WITH (FORCESEEK (PK_PingTargets (DeviceId, Target)))
                    ON state.DeviceId = claim.DeviceId
                    AND state.Target = claim.Target AND state.Generation = claim.Generation
                WHERE state.Enabled = 1 AND state.LeaseUntil > TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
                """).ToArrayAsync(token);
        }
        bool[] verified = new bool[leases.Count];
        if (held.Length == 0) return verified;
        PingTargetVerification[] checks = new PingTargetVerification[held.Length];
        for (int i = 0; i < held.Length; i++)
        {
            PingLease lease = leases[held[i]];
            checks[i] = new(lease.DeviceId, lease.DeviceVersion, lease.Target);
        }
        bool[] current = await devices.GetCurrentAsync(checks, token);
        for (int i = 0; i < held.Length; i++) verified[held[i]] = current[i];
        return verified;
    }

    public async Task<bool> CommitAsync(PingLease lease, PingSettingsSnapshot settings, PingMeasurement measurement,
        DateTimeOffset measuredAt, string location, CancellationToken token)
    {
        const int maxAttempts = 4;
        for (int attempt = 1; ; attempt++)
        {
            try { return await CommitOnceAsync(lease, settings, measurement, measuredAt, location, token); }
            catch (Exception ex) when (attempt < maxAttempts && IsRetryableConflict(ex))
            {
                // The failed transaction has been disposed. Revalidate the lease, device and
                // settings in a fresh context before writing the same measurement.
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(10, 51) * attempt), token);
            }
        }
    }

    private static bool IsRetryableConflict(Exception ex)
    {
        // EF Core can wrap a transient SqlException in InvalidOperationException or DbUpdateException.
        for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
        {
            if (cause is SqlException { Number: 1205 }) return true;
            // Backfill can insert the missing bucket between the live read and SaveChanges.
            if (cause is SqlException { Number: 2601 } collision &&
                collision.Message.Contains("IX_PingRollups_DeviceId_WindowStart_Target_Location", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private async Task<bool> CommitOnceAsync(PingLease lease, PingSettingsSnapshot settings, PingMeasurement measurement,
        DateTimeOffset measuredAt, string location, CancellationToken token)
    {
        byte[] version = new byte[8];
        if (settings.Version is not { Length: 12 } || !Convert.TryFromBase64String(settings.Version, version, out int length) ||
            length != version.Length || Convert.ToBase64String(version) != settings.Version) return false;

        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        // Keep the settings → target lock order used by settings updates. Separate statements in
        // one command prevent a join plan from locking the target before reading the policy.
        List<PingTargetState> targets = await db.PingTargets.FromSql($"""
            DECLARE @current binary(8);
            SELECT @current = [Version] FROM network.PingSettings WITH (HOLDLOCK) WHERE [Name] = N'central';
            IF @current IS NULL THROW 50001, 'Central Ping settings are missing.', 1;
            SELECT * FROM network.PingTargets WITH (UPDLOCK, HOLDLOCK)
            WHERE @current = {version} AND DeviceId = {lease.DeviceId} AND Target = {lease.Target}
              AND Generation = {lease.Generation} AND Enabled = 1
              AND LeaseUntil > TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
            """).ToListAsync(token);
        if (targets.Count == 0) return false;
        PingTargetState state = targets.Single();
        Reachability previous = state.State;
        if (IsStale(state.MeasuredAt, measuredAt, settings.IntervalSeconds))
        {
            state.State = Reachability.Unknown;
            state.Successes = state.Failures = 0;
        }
        PingStateMachine.Apply(state, measurement, settings);
        DeviceMonitoringContext? context = null;
        if (previous != state.State && transitionSinks?.Any() == true)
        {
            context = await devices.VerifyAsync(new(lease.DeviceId, lease.DeviceVersion, lease.Target), token);
            if (context is null) return false;
        }
        else if (!await devices.IsCurrentAsync(lease.DeviceId, lease.DeviceVersion, lease.Target, token)) return false;

        state.MeasuredAt = measuredAt.ToUniversalTime(); state.Location = location;
        DateTimeOffset receivedAt = await DatabaseNowAsync(db, token);
        state.DueAt = receivedAt.AddSeconds(settings.IntervalSeconds);
        PingSample sample = new(lease.DeviceId, lease.Target, measurement.Address, location, lease.Generation,
            measuredAt, receivedAt, measurement.Outcome, measurement.LatencyMilliseconds) { AdapterId = state.AdapterId };
        db.PingSamples.Add(sample);
        await PingRollupWriter.AddAsync(db, sample, backfill: false, token);
        if (previous != state.State)
        {
            db.PingStateEvents.Add(new PingStateEvent { DeviceId = lease.DeviceId, Target = lease.Target, Generation = lease.Generation,
                OccurredAt = measuredAt.ToUniversalTime(), Previous = previous, Current = state.State });
            if (context is not null)
            {
                PingTransition transition = new(lease.DeviceId, lease.Target, lease.Generation, measuredAt.ToUniversalTime(), previous, state.State, context, state.LastTransitionGeneration);
                foreach (IPingTransitionSink sink in transitionSinks!)
                    await sink.RecordAsync(transition, db.Database.GetDbConnection(), tx.GetDbTransaction(), token);
                state.LastTransitionGeneration = lease.Generation;
            }
        }
        await db.SaveChangesAsync(token);
        await using System.Data.Common.DbCommand finish = db.Database.GetDbConnection().CreateCommand();
        finish.Transaction = tx.GetDbTransaction();
        finish.CommandText = """
            UPDATE network.PingTargets SET LeaseUntil = NULL
            WHERE DeviceId = @id AND Target = @target AND Generation = @generation
              AND LeaseUntil > TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
            """;
        Add(finish, "@id", SqlDbType.UniqueIdentifier, lease.DeviceId);
        Add(finish, "@target", SqlDbType.NVarChar, lease.Target, 253);
        Add(finish, "@generation", SqlDbType.BigInt, lease.Generation);
        if (await finish.ExecuteNonQueryAsync(token) != 1) return false;
        await tx.CommitAsync(token);
        return true;
    }

    public async Task<DevicePingStatus> GetStatusAsync(Guid id, IReadOnlyList<string> targets, string deviceVersion, CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        (StatusTarget[] rows, PingPolicy policy) = await ReadStatusAsync(db, [id], targets.ToArray(), token);
        return MapStatus(id, targets, deviceVersion, rows, policy, clock.GetUtcNow());
    }

    public async Task<IReadOnlyDictionary<Guid, DevicePingStatus>> GetStatusesAsync(IReadOnlyList<PingDeviceSnapshot> devicesToRead, CancellationToken token)
    {
        if (devicesToRead.Count > 250) throw new ArgumentOutOfRangeException(nameof(devicesToRead));
        if (devicesToRead.Count == 0) return new Dictionary<Guid, DevicePingStatus>();
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        Guid[] ids = devicesToRead.Select(x => x.Id).ToArray();
        string[] targets = devicesToRead.SelectMany(x => x.Targets).Distinct(StringComparer.Ordinal).ToArray();
        (StatusTarget[] rows, PingPolicy policy) = await ReadStatusAsync(db, ids, targets, token);
        ILookup<Guid, StatusTarget> lookup = rows.ToLookup(x => x.DeviceId);
        DateTimeOffset now = clock.GetUtcNow();
        return devicesToRead.ToDictionary(x => x.Id, x => MapStatus(x.Id, x.Targets, Convert.ToBase64String(x.Version), lookup[x.Id], policy, now));
    }

    private sealed record StatusTarget(Guid DeviceId, string Target, byte[] DeviceVersion, string? ResolvedAddress,
        string Location, Reachability State, PingOutcome? Outcome, double? LatencyMilliseconds, DateTimeOffset? MeasuredAt);

    // Each compiled query is bound to exactly one EF model. Do not keep retired models alive.
    private static readonly ConditionalWeakTable<IModel, Func<NetworkDbContext, Guid[], string[], IAsyncEnumerable<StatusRow>>> TargetQueries = new();

    // Keep settings when no targets match and targets before settings initialization.
    private static Func<NetworkDbContext, Guid[], string[], IAsyncEnumerable<StatusRow>> CompileTargets(IModel _) =>
        EF.CompileAsyncQuery((NetworkDbContext db, Guid[] ids, string[] names) =>
            from setting in db.PingSettings.Where(x => x.Name == "central").DefaultIfEmpty()
            from target in db.PingTargets.Where(x => ids.Contains(x.DeviceId) && x.Enabled && names.Contains(x.Target)).DefaultIfEmpty()
            select new StatusRow(
                target == null ? null : new StatusTarget(target.DeviceId, target.Target, target.DeviceVersion,
                    target.ResolvedAddress, target.Location, target.State, target.Outcome, target.LatencyMilliseconds, target.MeasuredAt),
                setting == null ? null : new PingPolicy(setting.IntervalSeconds, setting.TimeoutSeconds, setting.FailureThreshold, setting.SuccessThreshold)));

    private static async Task<(StatusTarget[], PingPolicy)> ReadStatusAsync(NetworkDbContext db, Guid[] ids, string[] names, CancellationToken token)
    {
        StatusRow[] rows = await TargetQueries.GetValue(db.Model, CompileTargets)(db, ids, names).ToArrayAsync(token);
        return (rows.Select(x => x.Target).OfType<StatusTarget>().ToArray(), rows[0].Policy ?? new PingPolicy(30, 2, 3, 2));
    }

    private sealed record StatusRow(StatusTarget? Target, PingPolicy? Policy);

    public async Task<IReadOnlyDictionary<Guid, PingOverviewStatus>> GetOverviewAsync(IReadOnlyList<PingDeviceSnapshot> devices, CancellationToken token)
    {
        if (devices.Count > DeviceOverviewPage.MaximumPageSize) throw new ArgumentOutOfRangeException(nameof(devices));
        Dictionary<Guid, PingOverviewStatus> result = new(devices.Count);
        if (devices.Count == 0) return result;
        Guid[] ids = devices.Select(device => device.Id).ToArray();
        string[] targets = devices.SelectMany(device => device.Targets).Distinct(StringComparer.Ordinal).ToArray();
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        Dictionary<(Guid DeviceId, string Target), OverviewTarget> rows = await db.PingTargets.AsNoTracking()
            .Where(state => ids.Contains(state.DeviceId) && state.Enabled && targets.Contains(state.Target))
            .Select(state => new OverviewTarget(state.DeviceId, state.Target, state.DeviceVersion, state.State, state.Outcome, state.MeasuredAt))
            .ToDictionaryAsync(state => (state.DeviceId, state.Target), token);
        int interval = await db.PingSettings.AsNoTracking().Where(setting => setting.Name == "central")
            .Select(setting => (int?)setting.IntervalSeconds).SingleOrDefaultAsync(token) ?? 30;
        DateTimeOffset now = clock.GetUtcNow();
        foreach (PingDeviceSnapshot device in devices)
        {
            PingOverviewStatus? best = null;
            int bestPriority = int.MaxValue;
            foreach (string target in device.Targets)
            {
                rows.TryGetValue((device.Id, target), out OverviewTarget? row);
                if (row is not null && !row.Version.AsSpan().SequenceEqual(device.Version)) row = null;
                bool stale = IsStale(row?.MeasuredAt, now, interval);
                Reachability state = stale ? Reachability.Unknown : row?.State ?? Reachability.Unknown;
                int priority = PingOverviewStatus.Priority(state);
                if (priority >= bestPriority) continue;
                best = new(target, state, Describe(state, row?.Outcome, row?.MeasuredAt, stale), row?.MeasuredAt);
                bestPriority = priority;
                if (state == Reachability.Unreachable) break;
            }
            if (best is not null) result.Add(device.Id, best);
        }
        return result;
    }

    private sealed record OverviewTarget(Guid DeviceId, string Target, byte[] Version, Reachability State, PingOutcome? Outcome, DateTimeOffset? MeasuredAt);

    private static DevicePingStatus MapStatus(Guid id, IReadOnlyList<string> targets, string deviceVersion, IEnumerable<StatusTarget> rows, PingPolicy policy, DateTimeOffset now)
    {
        Dictionary<string, StatusTarget> byTarget = rows.ToDictionary(x => x.Target, StringComparer.Ordinal);
        List<PingTargetStatus> result = new(targets.Count);
        foreach (string? target in targets)
        {
            byTarget.TryGetValue(target, out StatusTarget? state);
            if (state is null || Convert.ToBase64String(state.DeviceVersion) != deviceVersion)
            {
                result.Add(new(target, null, "central", Reachability.Unknown, "尚無量測資料", null, null, null, false));
                continue;
            }
            bool stale = IsStale(state.MeasuredAt, now, policy.IntervalSeconds);
            string display = Describe(state.State, state.Outcome, state.MeasuredAt, stale);
            result.Add(new(target, state.ResolvedAddress, state.Location, stale ? Reachability.Unknown : state.State, display,
                state.Outcome, state.LatencyMilliseconds, state.MeasuredAt, stale));
        }
        return new(id, result, policy);
    }

    private static string Describe(Reachability state, PingOutcome? outcome, DateTimeOffset? measuredAt, bool stale) =>
        measuredAt is null ? "尚無量測資料" : stale ? "資料過期" : outcome switch
        {
            PingOutcome.DnsError => "DNS 解析失敗",
            PingOutcome.PermissionDenied => "監測器權限不足",
            PingOutcome.MonitorError => "監測器錯誤",
            _ => state switch { Reachability.Reachable => "可達", Reachability.Unreachable => "不可達", _ => "待確認" }
        };

    private static bool IsStale(DateTimeOffset? measuredAt, DateTimeOffset now, int intervalSeconds) =>
        measuredAt is { } time && now - time > TimeSpan.FromSeconds(Math.Max(90, 2 * intervalSeconds));

    private static int Spread(Guid id, string target, int interval)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{id:D}/{target}"));
        return (int)(BinaryPrimitives.ReadUInt32BigEndian(hash) % (uint)interval);
    }
    private static async Task<DateTimeOffset> DatabaseNowAsync(NetworkDbContext db, CancellationToken token)
    {
        await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = "SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')";
        return (DateTimeOffset)(await command.ExecuteScalarAsync(token))!;
    }
    private static void Add(System.Data.Common.DbCommand command, string name, SqlDbType type, object value, int size = 0)
    {
        SqlParameter? parameter = new(name, type) { Value = value };
        if (size > 0) parameter.Size = size;
        command.Parameters.Add(parameter);
    }
}
