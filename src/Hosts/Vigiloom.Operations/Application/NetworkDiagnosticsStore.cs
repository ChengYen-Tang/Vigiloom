using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Operations;
using Vigiloom.Operations.Domain;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application;

/// <summary>Stores only live Network scanner snapshots.</summary>
public sealed class NetworkDiagnosticsStore(IDbContextFactory<OperationsDbContext> contexts)
{
    public async Task<int> CleanupExpiredAsync(CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        return await db.Database.ExecuteSqlRawAsync("DELETE FROM [operations].[NetworkDiagnostics] WHERE [LeaseUntil] <= TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')", token);
    }
    public async Task SaveAsync(NetworkDiagnosticUpdate input, CancellationToken token)
    {
        if (input.BootId.Version != 7 || input.Ping is null || input.Speed is null ||
            input.Ping.ConsecutiveFailures < 0 || input.Speed.ConsecutiveFailures < 0 ||
            !Enum.IsDefined(input.Ping.FailureKind) || !Enum.IsDefined(input.Speed.FailureKind))
            throw new ArgumentException("Invalid scanner observation.");
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        // Serialize first reports for the same boot. Readers filter expired leases and retention removes them.
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @now datetimeoffset(7) = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00');
            MERGE [operations].[NetworkDiagnostics] WITH (HOLDLOCK) AS d
            USING (VALUES ({input.BootId}, {input.Ping.LastSuccess}, {input.Ping.LastFailure},
                {input.Ping.ConsecutiveFailures}, {(short)input.Ping.FailureKind}, {input.Speed.LastSuccess},
                {input.Speed.LastFailure}, {input.Speed.ConsecutiveFailures}, {(short)input.Speed.FailureKind}))
                AS s(Id, PingSuccessAt, PingFailureAt, PingFailures, PingFailureKind,
                    SpeedSuccessAt, SpeedFailureAt, SpeedFailures, SpeedFailureKind)
            ON d.Id = s.Id
            WHEN MATCHED THEN UPDATE SET ObservedAt = @now, LeaseUntil = DATEADD(second, 120, @now),
                PingSuccessAt = s.PingSuccessAt, PingFailureAt = s.PingFailureAt,
                PingFailures = s.PingFailures, PingFailureKind = s.PingFailureKind,
                SpeedSuccessAt = s.SpeedSuccessAt, SpeedFailureAt = s.SpeedFailureAt,
                SpeedFailures = s.SpeedFailures, SpeedFailureKind = s.SpeedFailureKind
            WHEN NOT MATCHED THEN INSERT (Id, ObservedAt, LeaseUntil, PingSuccessAt, PingFailureAt,
                PingFailures, PingFailureKind, SpeedSuccessAt, SpeedFailureAt, SpeedFailures, SpeedFailureKind)
            VALUES (s.Id, @now, DATEADD(second, 120, @now), s.PingSuccessAt, s.PingFailureAt,
                s.PingFailures, s.PingFailureKind, s.SpeedSuccessAt, s.SpeedFailureAt, s.SpeedFailures, s.SpeedFailureKind);
            """, token);
    }

    public async Task<WorkerDiagnosticsInfo> ReadAsync(CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        DateTimeOffset now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
        NetworkDiagnostic[] rows = await db.NetworkDiagnostics.AsNoTracking().Where(x => x.LeaseUntil > now).ToArrayAsync(token);
        return new(now, rows.Select(x => new WorkerDiagnosticInfo(x.Id, x.ObservedAt, x.LeaseUntil,
            new(x.PingSuccessAt, x.PingFailureAt, x.PingFailures, (ScannerDiagnosticFailure)x.PingFailureKind),
            new(x.SpeedSuccessAt, x.SpeedFailureAt, x.SpeedFailures, (ScannerDiagnosticFailure)x.SpeedFailureKind))).ToArray());
    }
}
