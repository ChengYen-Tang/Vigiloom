using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Security.Domain.Baseline;
using Vigiloom.Security.Persistence;
using Vigiloom.Security.Application.Intelligence.Baselines;

namespace Vigiloom.Security.Application.Baseline;

/// <summary>Stores baseline results with the Agent receiver's receipt transaction.</summary>
public sealed class BaselineWriter : IBaselineWriter
{
    public async Task<bool> WriteAsync(DbConnection connection, DbTransaction transaction, Guid agentId, Guid deviceId,
        long deviceGeneration, BaselineBatch batch, DateTimeOffset receivedAt, CancellationToken cancellationToken)
    {
        DbContextOptions<SecurityAnalysisDbContext> options = new DbContextOptionsBuilder<SecurityAnalysisDbContext>()
            .UseSqlServer(connection, sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)
                .MigrationsHistoryTable("__EFMigrationsHistory", "security")).Options;
        await using SecurityAnalysisDbContext db = new(options);
        await db.Database.UseTransactionAsync(transaction, cancellationToken);
        Guid[] sourceIds = batch.Items.Select(x => x.SourceId).Distinct().ToArray();
        Guid[] revisionIds = batch.Items.Select(x => x.RevisionId).Distinct().ToArray();
        Dictionary<Guid, Domain.Intelligence.IntelligenceSource>? sources = await db.IntelligenceSources.AsNoTracking().Where(x => sourceIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var published = await db.IntelligenceActivationEvents.AsNoTracking()
            .Where(x => sourceIds.Contains(x.SourceId) && revisionIds.Contains(x.RevisionId))
            .Select(x => new { x.SourceId, x.RevisionId }).Distinct().ToArrayAsync(cancellationToken);
        HashSet<(Guid SourceId, Guid RevisionId)>? publishedPairs = published.Select(x => (x.SourceId, x.RevisionId)).ToHashSet();
        Dictionary<Guid, Domain.Intelligence.IntelligenceRevision>? revisions = await db.IntelligenceRevisions.AsNoTracking().Where(x => revisionIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        foreach (BaselineResult? item in batch.Items)
        {
            if (!sources.TryGetValue(item.SourceId, out Domain.Intelligence.IntelligenceSource? source) || !publishedPairs.Contains((item.SourceId, item.RevisionId))) return false;
            BaselineDefinition? definition = BaselineDefinitions.Find(source.Key);
            if (definition is not null)
            {
                if (definition.Check.Id != item.CheckId) return false;
            }
            else if (!BaselineEligibility.IsCustomKey(source.Key, source.Id) || !revisions.TryGetValue(item.RevisionId, out Domain.Intelligence.IntelligenceRevision? revision) ||
                     BaselineEligibility.ReadCustom(revision, source.Id)?.Id != item.CheckId) return false;
        }
        foreach (BaselineResult? item in batch.Items)
            db.Set<BaselineObservation>().Add(new BaselineObservation
            {
                AgentId = agentId, DeviceId = deviceId, DeviceGeneration = deviceGeneration, BatchId = batch.BatchId,
                SourceId = item.SourceId, RevisionId = item.RevisionId, ActivationVersion = item.ActivationVersion,
                CheckId = item.CheckId, ObservedAt = item.ObservedAt, ReceivedAt = receivedAt, OperatingSystem = item.OperatingSystem,
                Outcome = item.Outcome, Evidence = item.Evidence
            });
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }
}
