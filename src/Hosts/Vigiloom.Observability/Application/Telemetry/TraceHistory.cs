using Microsoft.EntityFrameworkCore;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Bounded, service-scoped trace history; callers must enforce read authorization.</summary>
internal sealed class TraceHistory(IDbContextFactory<ServiceObservabilityDbContext> contexts)
{
    internal const int PageSize = 25;
    internal const int MaximumPage = 100;
    internal sealed record Page(IReadOnlyList<TraceSpan> Items, bool HasMore, bool Truncated);

    internal async Task<Page> QueryAsync(Guid serviceId, DateTimeOffset from, DateTimeOffset to, int page,
        CancellationToken token, byte[]? traceId = null, Guid? instanceId = null)
    {
        Validate(serviceId, from, to, page, traceId);
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        IQueryable<TraceSpan> query = Filter(db, serviceId, from, to, traceId, instanceId)
            .AsNoTrackingWithIdentityResolution().Include(x => x.Context);
        TraceSpan[] rows = await query.OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.RowId)
            .Skip((page - 1) * PageSize).Take(PageSize + 1).ToArrayAsync(token);
        return new(rows.Take(PageSize).ToArray(), rows.Length > PageSize && page < MaximumPage,
            rows.Length > PageSize && page == MaximumPage);
    }

    internal static void Validate(Guid serviceId, DateTimeOffset from, DateTimeOffset to, int page, byte[]? traceId)
    {
        if (serviceId.Version != 7 || from.Offset != TimeSpan.Zero || to.Offset != TimeSpan.Zero ||
            to <= from || to - from > TimeSpan.FromDays(31) || page is < 1 or > MaximumPage ||
            traceId is not null && (traceId.Length != 16 || traceId.AsSpan().IndexOfAnyExcept((byte)0) < 0))
            throw new ArgumentException("A service, UTC range up to 31 days, valid page and trace identifier are required.");
    }

    internal static IQueryable<TraceSpan> Filter(ServiceObservabilityDbContext db, Guid serviceId,
        DateTimeOffset from, DateTimeOffset to, byte[]? traceId, Guid? instanceId)
    {
        IQueryable<TraceSpan> query = db.TraceSpans.AsNoTracking()
            .Where(x => x.ServiceId == serviceId && x.StartedAt >= from && x.StartedAt < to);
        if (instanceId.HasValue) query = query.Where(x => x.InstanceId == instanceId);
        if (traceId is not null) query = query.Where(x => x.TraceId == traceId);
        return query;
    }
}
