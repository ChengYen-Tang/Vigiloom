using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Operations;
using Vigiloom.Network.Domain;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Network.Application;

public sealed class PingSettings(IDbContextFactory<NetworkDbContext> contexts, TimeProvider clock, IOperationAuditWriter<OperationAudit> audit) : IPingSettings
{
    public static bool Valid(PingSettingsInput input) => PingSettingsLimits.IsValid(input.IntervalSeconds, input.TimeoutSeconds,
        input.FailureThreshold, input.SuccessThreshold, input.MaxConcurrency);

    public async Task<PingSettingsSnapshot> GetAsync(CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        PingSetting? setting = await db.PingSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Name == "central", token);
        return Map(setting ?? new PingSetting());
    }

    public async Task EnsureAsync(CancellationToken token) => await GetOrCreateAsync(token);

    internal async Task<PingSettingsSnapshot> GetOrCreateAsync(CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        PingSetting? existing = await db.PingSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Name == "central", token);
        if (existing is not null) return Map(existing);
        PingSetting setting = new() { CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow() };
        db.PingSettings.Add(setting);
        try
        {
            await db.SaveChangesAsync(token);
            return Map(setting);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return Map(await db.PingSettings.AsNoTracking().SingleAsync(x => x.Name == "central", token));
        }
    }

    /// <returns>The snapshot saved by this transaction, or null on a version conflict.</returns>
    public async Task<PingSettingsSnapshot?> UpdateAsync(PingSettingsInput input, Guid actor, CancellationToken token)
    {
        if (!Valid(input)) throw new ArgumentException("Invalid Ping settings.", nameof(input));
        if (actor == Guid.Empty) throw new ArgumentException("An administrator is required.", nameof(actor));
        byte[] version;
        try { version = Convert.FromBase64String(input.Version ?? ""); }
        catch (FormatException) { return null; }
        if (version.Length is not (0 or 8)) return null;
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        PingSetting? setting = await db.PingSettings.SingleOrDefaultAsync(x => x.Name == "central", token);
        if (setting is null)
        {
            if (version.Length != 0) return null;
            setting = new PingSetting { CreatedAt = clock.GetUtcNow() };
            db.PingSettings.Add(setting);
        }
        else
        {
            if (version.Length != 8) return null;
            db.Entry(setting).Property(x => x.Version).OriginalValue = version;
        }
        PingSettingsAuditValues previous = Values(setting);
        string previousVersion = Convert.ToBase64String(setting.Version);
        setting.IntervalSeconds = input.IntervalSeconds; setting.TimeoutSeconds = input.TimeoutSeconds;
        setting.FailureThreshold = input.FailureThreshold; setting.SuccessThreshold = input.SuccessThreshold;
        setting.MaxConcurrency = input.MaxConcurrency; setting.UpdatedAt = clock.GetUtcNow(); setting.UpdatedBy = actor;
        db.Entry(setting).Property(x => x.UpdatedAt).IsModified = true;
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateConcurrencyException) { return null; }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 }) { return null; }
        DateTimeOffset latestDue = clock.GetUtcNow().AddSeconds(input.IntervalSeconds);
        await db.PingTargets.Where(x => x.Enabled && x.DueAt > latestDue)
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.DueAt, latestDue), token);
        await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new OperationAudit(actor, setting.Id, setting.UpdatedAt, new PingSettingsChanged(previous, Values(setting), previousVersion,
                Convert.ToBase64String(setting.Version))), token);
        await transaction.CommitAsync(token);
        return Map(setting);
    }

    public static PingSettingsSnapshot Map(PingSetting setting) => new(setting.IntervalSeconds, setting.TimeoutSeconds, setting.FailureThreshold,
        setting.SuccessThreshold, setting.MaxConcurrency, Convert.ToBase64String(setting.Version));

    internal static PingSettingsAuditValues Values(PingSetting setting) => new(setting.IntervalSeconds, setting.TimeoutSeconds,
        setting.FailureThreshold, setting.SuccessThreshold, setting.MaxConcurrency, setting.RawRetentionDays, setting.RollupRetentionDays);
}
