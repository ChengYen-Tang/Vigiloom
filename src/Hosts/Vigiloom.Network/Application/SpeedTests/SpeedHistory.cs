using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.SpeedTests;
using Vigiloom.Network.Domain.SpeedTests;
using Vigiloom.Network.Persistence;

namespace Vigiloom.Network.Application.SpeedTests;

public sealed class SpeedHistory(IDbContextFactory<NetworkDbContext> contexts) : ISpeedHistoryClient
{
    public const int PageSize = 50;
    public const int MaxTrend = 1000;
    private static readonly Expression<Func<SpeedRun, SpeedRunSummary>> Summary = run => new SpeedRunSummary(
        run.Id, run.RequestedAt, run.StartedAt, run.CompletedAt, run.Automatic, run.State, run.Location, run.Server,
        run.DownloadMbps, run.UploadMbps, run.LatencyMilliseconds, run.Bytes, run.CancellationRequested);
    private static readonly Func<SpeedRun, SpeedRunSummary> MapSummary = Summary.Compile();
    public static bool Valid(SpeedHistoryQuery query) => SpeedHistoryValidation.Valid(query);
    public async Task<SpeedHistoryPage> QueryAsync(SpeedHistoryQuery query, CancellationToken token)
    {
        if (!Valid(query)) throw new ArgumentException("Use a UTC range of at most 31 days and a valid page/sort.");
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<SpeedRun> runs = db.SpeedRuns.AsNoTracking().Where(x => x.RequestedAt >= query.From && x.RequestedAt < query.To);
        if (!string.IsNullOrWhiteSpace(query.Search)) runs = runs.Where(x => x.Server != null && x.Server.Contains(query.Search));
        int total = await runs.CountAsync(token);
        IOrderedQueryable<SpeedRun> sorted = (query.Sort, query.Descending) switch
        {
            ("download", false) => runs.OrderBy(x => x.DownloadMbps), ("download", true) => runs.OrderByDescending(x => x.DownloadMbps),
            ("upload", false) => runs.OrderBy(x => x.UploadMbps), ("upload", true) => runs.OrderByDescending(x => x.UploadMbps),
            (_, false) => runs.OrderBy(x => x.RequestedAt), _ => runs.OrderByDescending(x => x.RequestedAt)
        };
        List<SpeedRunSummary> rows = await sorted.ThenBy(x => x.RowId).Skip((query.Page - 1) * PageSize)
            .Take(PageSize).Select(Summary).ToListAsync(token);
        List<SpeedRunSummary> trend = await runs.OrderBy(x => x.RequestedAt).ThenBy(x => x.RowId)
            .Take(MaxTrend + 1).Select(Summary).ToListAsync(token);
        bool truncated = trend.Count > MaxTrend;
        if (truncated) trend.RemoveAt(MaxTrend);
        DateTimeOffset? earliest = await db.SpeedRuns.MinAsync(x => (DateTimeOffset?)x.RequestedAt, token);
        SpeedRunSummary? latest = truncated
            ? await runs.Where(x => x.State == SpeedTestState.Success).OrderByDescending(x => x.RequestedAt)
                .ThenByDescending(x => x.RowId).Select(Summary).FirstOrDefaultAsync(token)
            : trend.FindLast(x => x.State == SpeedTestState.Success);
        SpeedSetting? settings = await db.SpeedSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Name == "central", token);
        return new(rows, total, query.Page, PageSize, trend, truncated, earliest, settings?.RetentionDays ?? SpeedRetentionLimits.DefaultDays)
        {
            LatestSuccessfulRun = latest,
            NextAutomaticAt = settings is { Automatic: true } ? settings.NextAutomaticAt : null
        };
    }
    public async Task<SpeedRunDetails?> GetAsync(Guid id, CancellationToken token)
    {
        await using NetworkDbContext db = await contexts.CreateDbContextAsync(token);
        SpeedRun? run = await db.SpeedRuns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token);
        return run is null ? null : new(Map(run), run.MaxMiB, run.TimeoutSeconds, run.Provider, run.City, run.Country, run.Isp, run.Latitude, run.Longitude, run.DiagnosticCode);
    }
    public static SpeedRunSummary Map(SpeedRun run) => MapSummary(run);
}
