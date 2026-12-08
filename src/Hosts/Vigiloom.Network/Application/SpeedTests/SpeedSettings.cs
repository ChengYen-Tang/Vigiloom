using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Network.Domain.SpeedTests;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Network.Application.SpeedTests;

public sealed class SpeedSettings(IDbContextFactory<NetworkDbContext> contexts, IOperationAuditWriter<OperationAudit> audit) : ISpeedSettings
{
    public static bool Valid(SpeedSettingsInput input) => SpeedSettingsLimits.IsValid(input.IntervalHours, input.MaxMiB, input.TimeoutSeconds);
    public async Task<SpeedSettingsSnapshot> GetAsync(CancellationToken token)
    {
        await SpeedDatabase.EnsureAsync(contexts, token);
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        SpeedSetting setting = await db.SpeedSettings.AsNoTracking().SingleAsync(x => x.Name == "central", token);
        return await SnapshotAsync(db, setting, await SpeedDatabase.NowAsync(db, token), token);
    }
    public async Task<SpeedSettingsSnapshot?> UpdateAsync(SpeedSettingsInput input, Guid actor, CancellationToken token)
    {
        if (!Valid(input) || actor == Guid.Empty) throw new ArgumentException("Invalid settings or administrator.");
        await SpeedDatabase.EnsureAsync(contexts, token);
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        SpeedSetting? setting = await SpeedDatabase.LockAsync(db, token);
        if (!string.Equals(Convert.ToBase64String(setting.Version), input.Version, StringComparison.Ordinal)) return null;
        DateTimeOffset now = await SpeedDatabase.NowAsync(db, token);
        SpeedSettingsAuditValues previous = Values(setting);
        string previousVersion = Convert.ToBase64String(setting.Version);
        bool changedSchedule = setting.Automatic != input.Automatic || setting.IntervalHours != input.IntervalHours;
        setting.Automatic = input.Automatic;
        setting.IntervalHours = input.IntervalHours; setting.MaxMiB = input.MaxMiB; setting.TimeoutSeconds = input.TimeoutSeconds;
        if (!input.Automatic)
        {
            await db.SpeedRuns.Where(x => x.Automatic && x.State == SpeedTestState.Queued).ExecuteUpdateAsync(update => update
                .SetProperty(x => x.State, SpeedTestState.Cancelled).SetProperty(x => x.CompletedAt, now)
                .SetProperty(x => x.CancellationRequested, true).SetProperty(x => x.DiagnosticCode, "automatic_disabled"), token);
            await db.SpeedRuns.Where(x => x.Automatic && x.State == SpeedTestState.Running)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.CancellationRequested, true), token);
        }
        setting.NextAutomaticAt = !input.Automatic ? null : changedSchedule || setting.NextAutomaticAt is null
            ? SpeedDatabase.NextAutomatic(now, input.IntervalHours) : setting.NextAutomaticAt;
        setting.UpdatedAt = now; setting.UpdatedBy = actor;
        db.Entry(setting).Property(x => x.UpdatedAt).IsModified = true;
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            new OperationAudit(actor, setting.Id, now, new SpeedSettingsChanged(previous, Values(setting), previousVersion,
                Convert.ToBase64String(setting.Version))), token);
        SpeedSettingsSnapshot snapshot = await SnapshotAsync(db, setting, now, token);
        await transaction.CommitAsync(token);
        return snapshot;
    }
    private static SpeedSettingsAuditValues Values(SpeedSetting setting) =>
        new(setting.Automatic, setting.IntervalHours, setting.MaxMiB, setting.TimeoutSeconds);
    private static async Task<SpeedSettingsSnapshot> SnapshotAsync(NetworkDbContext db, SpeedSetting setting, DateTimeOffset now, CancellationToken token)
    {
        IQueryable<SpeedRun> reservations = db.SpeedRuns.Where(x => (x.StartedAt ?? x.RequestedAt) > now.AddHours(-24));
        int total = await reservations.CountAsync(token);
        return new(setting.Automatic, setting.IntervalHours, setting.MaxMiB, setting.TimeoutSeconds,
            Convert.ToBase64String(setting.Version), setting.NextAutomaticAt, total);
    }
}
