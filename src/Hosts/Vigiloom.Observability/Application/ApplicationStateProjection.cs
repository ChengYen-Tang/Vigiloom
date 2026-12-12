using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Security.Cryptography;
using Vigiloom.Contracts.Services;
using Vigiloom.Observability.Application.Health;
using Vigiloom.Observability.Persistence;

namespace Vigiloom.Observability.Application;

/// <summary>Applies the resource-owned application state to an existing observation record.</summary>
public sealed class ApplicationStateProjection(IDbContextFactory<ServiceObservabilityDbContext> contexts,
    IEnumerable<IHealthTransitionSink>? transitions = null)
{
    public async Task InvalidatePublicationAsync(Guid id, CancellationToken token, Guid? deliveryId = null, byte[]? payloadHash = null)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        if (deliveryId is { } delivery)
        {
            if (delivery.Version != 7 || payloadHash?.Length != 32) throw new ArgumentException("A work ID and payload hash are required.");
            int inserted = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO scheduling.WorkReceipts (MessageId, PayloadHash, Result, CompletedAt)
                SELECT {delivery}, {payloadHash}, NULL, SYSDATETIMEOFFSET()
                WHERE NOT EXISTS (SELECT 1 FROM scheduling.WorkReceipts WITH (UPDLOCK, HOLDLOCK) WHERE MessageId = {delivery})
                """, token);
            if (inserted == 0)
            {
                await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
                command.Transaction = tx.GetDbTransaction();
                command.CommandText = "SELECT PayloadHash FROM scheduling.WorkReceipts WHERE MessageId = @id";
                System.Data.Common.DbParameter? parameter = command.CreateParameter();
                parameter.ParameterName = "@id";
                parameter.Value = delivery;
                command.Parameters.Add(parameter);
                byte[]? savedHash = await command.ExecuteScalarAsync(token) as byte[];
                if (savedHash is null || !CryptographicOperations.FixedTimeEquals(savedHash, payloadHash))
                    throw new InvalidOperationException("The delivery ID is already associated with different work.");
                return;
            }
        }
        if (await HealthPublicationCoordinator.LockServiceAsync(db, id, token) is null) return;
        await HealthPublicationCoordinator.InvalidateAsync(db, id, await DiscoveryTransaction.NowAsync(db, token), token, transitions);
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
    }

    public async Task ApplyAsync(Guid id, Func<Guid, CancellationToken, Task<ManagedServiceSummary?>> loadCurrent, CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        Domain.MonitoredService? service = await HealthPublicationCoordinator.LockServiceAsync(db, id, token);
        if (service is null) return;
        // Read the authoritative state after taking the local lock so an older request cannot
        // restore a snapshot after a newer request has already applied a stop or archive.
        ManagedServiceSummary current = await loadCurrent(id, token) ?? throw new InvalidOperationException("Application not found in the resource service.");
        bool archived = current.ArchivedAt is not null;
        bool stopped = current.StoppedAt is not null;
        bool relink = service.SourceId != current.SourceId;
        bool stateChanged = (service.ArchivedAt is not null) != archived || (service.RevokedAt is not null) != stopped;
        if (!stateChanged && !relink) return;
        DateTimeOffset now = await DiscoveryTransaction.NowAsync(db, token);
        if (stateChanged) await HealthPublicationCoordinator.InvalidateAsync(db, service.Id, now, token, transitions);
        if (archived)
        {
            if (service.ArchivedAt is null) service.Archive(now);
        }
        else
        {
            if (service.ArchivedAt is not null) service.Restore(now);
            if (stopped && service.RevokedAt is null) service.Revoke(now);
            if (!stopped && service.RevokedAt is not null) service.Resume(now);
        }
        await db.SaveChangesAsync(token);
        if (relink)
        {
            // SourceId is part of the instance FK's alternate key. Update it in SQL in this transaction.
            await db.Services.Where(s => s.Id == id).ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.SourceId, current.SourceId).SetProperty(s => s.ApprovedAt, now).SetProperty(s => s.UpdatedAt, now), token);
        }
        await tx.CommitAsync(token);
    }
}
