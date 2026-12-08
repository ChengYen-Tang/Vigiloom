using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Network.Domain.SpeedTests;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Network.Application.SpeedTests;

internal static class SpeedDatabase
{
    public static async Task EnsureAsync(IDbContextFactory<NetworkDbContext> contexts, CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        if (await db.SpeedSettings.AnyAsync(x => x.Name == "central", token)) return;
        DateTimeOffset now = await NowAsync(db, token);
        SpeedSetting? setting = new() { CreatedAt = now, UpdatedAt = now };
        setting.NextAutomaticAt = NextAutomatic(now, setting.IntervalHours);
        db.SpeedSettings.Add(setting);
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 }) { }
    }
    public static Task<SpeedSetting> LockAsync(NetworkDbContext db, CancellationToken token) =>
        db.SpeedSettings.FromSqlRaw("SELECT * FROM network.SpeedSettings WITH (UPDLOCK,HOLDLOCK) WHERE Name=N'central'").SingleAsync(token);
    public static async Task<DateTimeOffset> NowAsync(NetworkDbContext db, CancellationToken token) =>
        await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
    public static DateTimeOffset NextAutomatic(DateTimeOffset now, int hours) => now.AddHours(hours);
}
