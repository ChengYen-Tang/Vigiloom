using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

/// <summary>Lists the resource-owned application identities for administration.</summary>
public sealed class ApplicationCatalog(IDbContextFactory<ResourcesDbContext> contexts, IApplicationSourceVerifier sources)
{
    public async Task<IReadOnlyList<ManagedServiceSummary>> ListAsync(int page, CancellationToken token)
    {
        if (page is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(page));
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        ApplicationService[] rows = await db.ApplicationServices.AsNoTracking().OrderBy(s => s.RowId).Skip((page - 1) * 50).Take(50).ToArrayAsync(token);
        Guid[] sourceIds = rows.Select(s => s.SourceId).Distinct().ToArray();
        Contracts.Resources.ApplicationSourceStatus[] statuses = await Task.WhenAll(sourceIds.Select(id => sources.GetAsync(id, token)));
        Dictionary<Guid, Contracts.Resources.ApplicationSourceStatus> bySource = sourceIds.Zip(statuses).ToDictionary(x => x.First, x => x.Second);
        return rows.Select(s => Map(s, bySource[s.SourceId])).ToArray();
    }

    public async Task<ManagedServiceSummary?> GetAsync(Guid id, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        ApplicationService? service = await db.ApplicationServices.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, token);
        return service is null ? null : Map(service, await sources.GetAsync(service.SourceId, token));
    }

    private static ManagedServiceSummary Map(ApplicationService service, Contracts.Resources.ApplicationSourceStatus source) => new(service.Id, service.DisplayName,
        service.Environment, service.SourceId, service.RevokedAt, Convert.ToBase64String(service.Version), source.Name, service.ArchivedAt, source.IsSelf);
}
