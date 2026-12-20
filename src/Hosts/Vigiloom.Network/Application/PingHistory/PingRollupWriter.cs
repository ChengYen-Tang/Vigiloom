using Microsoft.EntityFrameworkCore;
using Vigiloom.Network.Domain;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Network.Application.PingHistory;

/// <summary>Updates one bucket inside the caller's sample transaction.</summary>
internal static class PingRollupWriter
{
    internal static DateTimeOffset WindowStart(DateTimeOffset time)
    {
        long ticks = time.ToUniversalTime().Ticks;
        return new DateTimeOffset(ticks - ticks % TimeSpan.FromMinutes(5).Ticks, TimeSpan.Zero);
    }

    internal static async Task AddAsync(NetworkDbContext db, PingSample sample, CancellationToken token)
    {
        DateTimeOffset start = WindowStart(sample.OccurredAt);
        string? target = sample.Target;
        // Lock the bucket key or its insertion range in the unique index.
        PingRollup? bucket = await db.PingRollups.FromSqlRaw("""
            SELECT * FROM [network].[PingRollups]
            WITH (UPDLOCK, HOLDLOCK, INDEX(IX_PingRollups_DeviceId_WindowStart_Target_Location), FORCESEEK)
            """).SingleOrDefaultAsync(row => row.DeviceId == sample.DeviceId && row.WindowStart == start &&
                row.Target == target && row.Location == sample.Location && row.AdapterId == sample.AdapterId, token);
        if (bucket is null)
        {
            bucket = new PingRollup(sample.DeviceId, target, sample.Location, start) { AdapterId = sample.AdapterId };
            db.PingRollups.Add(bucket);
        }
        bucket.Add(sample);
        sample.MarkAggregated();
    }
}
