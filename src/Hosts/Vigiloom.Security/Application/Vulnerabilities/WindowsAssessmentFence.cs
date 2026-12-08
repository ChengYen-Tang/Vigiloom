using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Security.Application.Inventory;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities;

/// <summary>Revalidates all Windows assessment inputs while the caller holds the publication transaction.</summary>
internal static class WindowsAssessmentFence
{
    internal static async Task<bool> LockCurrentAsync(SecurityAnalysisDbContext db, IDbContextFactory<SecurityAnalysisDbContext> contexts, IAgentOwnerVerifier owners, InventoryOwner owner,
        WindowsProductAssessment assessment, TimeProvider clock, TimeSpan maximumAge, CancellationToken token)
    {
        IDbContextTransaction transaction = db.Database.CurrentTransaction ?? throw new InvalidOperationException("Assessment publication requires a transaction.");
        if (transaction.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("Assessment publication requires serializable isolation.");
        if (assessment.Status != WindowsEvaluationStatus.Ready || assessment.HostSnapshotId is null || assessment.Evidence is null ||
            assessment.Cves is null || maximumAge <= TimeSpan.Zero || maximumAge > TimeSpan.FromDays(30)) return false;
        if (await DeviceHistoryDeletion.IsDeletedAsync(db, owner.DeviceId, token)) return false;
        MsrcCandidateLookup? lookup = new(contexts, clock);
        if (!await lookup.IsCurrentAsync(db, assessment.Evidence, token) || assessment.Evidence.RevisionId is not { } revisionId ||
            !await MsrcRevisionEligibility.HasProductIndexAsync(db, revisionId, token)) return false;
        System.Data.Common.DbConnection? connection = db.Database.GetDbConnection();
        System.Data.Common.DbTransaction? sqlTransaction = transaction.GetDbTransaction();
        if (!await owners.IsCurrentAsync(owner, token) ||
            !await InventoryAgentLock.TryAcquireAsync(connection, sqlTransaction, owner.AgentId, 5000, token)) return false;
        DateTimeOffset now = clock.GetUtcNow();
        if ((assessment.CatalogComplete is null) != (assessment.CatalogCheckedAt is null) ||
            assessment.CatalogCheckedAt > now || assessment.CatalogEvidence?.Any(x => x.ObservedAt > now || x.ObservedAt < now.AddDays(-1)) == true) return false;
        WindowsHostEvidence? host = await WindowsHostInventory.LoadAsync(db, owner, now, maximumAge, token);
        WindowsPatchEvidence? quickFix = await WindowsPatchInventory.LoadAsync(db, owner, InventorySource.WindowsQuickFix, now, maximumAge, token);
        WindowsPatchEvidence? updates = await WindowsPatchInventory.LoadAsync(db, owner, InventorySource.WindowsUpdate, now, maximumAge, token);
        if (host?.SnapshotId != assessment.HostSnapshotId || MsrcWindowsProduct.ProductName(host?.Host) != assessment.Product ||
            quickFix?.SnapshotId != assessment.QuickFix?.SnapshotId || updates?.SnapshotId != assessment.Updates?.SnapshotId ||
            !await MsrcRevisionEligibility.HasProductIndexAsync(db, revisionId, token) || !await lookup.IsCurrentAsync(db, assessment.Evidence, token)) return false;
        now = clock.GetUtcNow();
        return Fresh(host!.ObservedAt) && (quickFix is null || Fresh(quickFix.ObservedAt)) && (updates is null || Fresh(updates.ObservedAt)) &&
            (assessment.CatalogCheckedAt is null || assessment.CatalogCheckedAt <= now && assessment.CatalogCheckedAt >= now.AddDays(-1)) &&
            assessment.CatalogEvidence?.All(x => x.ObservedAt <= now && x.ObservedAt >= now.AddDays(-1)) != false;

        bool Fresh(DateTimeOffset observed) => observed <= now.AddMinutes(5) && observed >= now.Subtract(maximumAge);
    }

}
