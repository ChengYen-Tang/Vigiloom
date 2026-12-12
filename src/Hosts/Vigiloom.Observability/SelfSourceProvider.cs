using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability;

/// <summary>Creates one persistent source for trusted internal Vigiloom telemetry.</summary>
internal sealed class SelfSourceProvider(IDbContextFactory<ServiceObservabilityDbContext> contexts, TimeProvider clock)
{
    public async Task<AuthenticatedSource> GetAsync(CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        ServiceSource? source = await db.Sources.AsNoTracking().SingleOrDefaultAsync(x => x.IsSelf, token);
        if (source is not null) return ReadIdentity(source);

        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        // Take the singleton key-range lock only during creation. The clustered index can scan all sources.
        source = await db.Sources.FromSqlRaw("SELECT * FROM service.Sources WITH (UPDLOCK, HOLDLOCK, INDEX(IX_Sources_IsSelf)) WHERE IsSelf = 1")
            .SingleOrDefaultAsync(token);
        if (source is null)
        {
            source = ServiceSource.CreateSelf(clock.GetUtcNow());
            db.Sources.Add(source);
            await db.SaveChangesAsync(token);
        }
        AuthenticatedSource identity = ReadIdentity(source);
        await transaction.CommitAsync(token);
        return identity;
    }

    private static AuthenticatedSource ReadIdentity(ServiceSource source) => source.RevokedAt is null
        ? new(source.Id, source.Version)
        : throw new InvalidOperationException("The internal telemetry source is revoked.");
}
