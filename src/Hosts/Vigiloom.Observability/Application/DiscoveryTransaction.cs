using Microsoft.EntityFrameworkCore;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application;

internal static class DiscoveryTransaction
{
    public static Task<DateTimeOffset> NowAsync(ServiceObservabilityDbContext db, CancellationToken token) =>
        db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
}
