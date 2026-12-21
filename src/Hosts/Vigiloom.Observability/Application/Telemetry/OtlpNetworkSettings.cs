using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Domain.Telemetry;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application.Telemetry;

internal static class OtlpNetworkSettings
{
    public static async Task<OtlpNetworks> ReadAsync(IDbContextFactory<ServiceObservabilityDbContext> contexts, CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        OtlpNetworkPolicy? row = await db.OtlpNetworkPolicies.AsNoTracking().SingleOrDefaultAsync(token);
        return row?.Snapshot() ?? new(true, [], "");
    }

    public static async Task<IResult> SaveAsync(UpdateOtlpNetworks command,
        IDbContextFactory<ServiceObservabilityDbContext> contexts, CancellationToken token)
    {
        if (command.ActorId.Version != 7 || command.Policy is not { Networks: not null } input) return Results.BadRequest();
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        OtlpNetworkPolicy? row = await db.OtlpNetworkPolicies
            .FromSqlRaw("SELECT * FROM [service].[OtlpNetworkPolicies] WITH (UPDLOCK, HOLDLOCK)").SingleOrDefaultAsync(token);
        if ((row is null ? "" : Convert.ToBase64String(row.Version)) != input.Version) return Results.Conflict();
        row ??= db.OtlpNetworkPolicies.Add(new()).Entity;
        if (!row.TryApply(input, command.ActorId)) return Results.BadRequest();
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return Results.Ok(row.Snapshot());
    }
}
