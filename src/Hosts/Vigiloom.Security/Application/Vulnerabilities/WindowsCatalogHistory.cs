using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Vulnerabilities;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities;

internal static class WindowsCatalogHistory
{
    // Recover only positive KB relations when the worker's in-memory cache is cold.
    // The current product, inventory, remediation list and reboot state are checked again by Correlate.
    internal static async Task<CatalogBatchResult> SupplementAsync(SecurityAnalysisDbContext db, InventoryOwner owner,
        Guid sourceId, string product, CatalogBatchResult batch, DateTimeOffset now, CancellationToken token)
    {
        int remaining = MicrosoftCatalogCache.MaximumRelationsPerBatch - batch.Evidence.Sum(x => x.SupersededKbs.Count);
        if (remaining <= 0 || batch.Unavailable.Count == 0) return batch;

        // Thousands of findings can share the same KB pair. Deduplicate before transferring it.
        string missing = System.Text.Json.JsonSerializer.Serialize(batch.Unavailable);
        WindowsCatalogReference[] prior = await db.Database.SqlQuery<WindowsCatalogReference>($"""
            SELECT DISTINCT TOP ({remaining + 1}) r.InstalledKb, r.SupersededKb, r.UpdateId, r.ObservedAt
            FROM security.VulnerabilityCoverage c
            JOIN security.VulnerabilityFindings f ON f.DeviceId = c.DeviceId AND f.SourceId = c.SourceId AND f.LastRunId = c.RunId
            JOIN security.VulnerabilityEvaluations e ON e.FindingId = f.Id AND e.RunId = COALESCE(f.LastEvidenceRunId, f.LastRunId)
            JOIN security.WindowsFindingEvidence w ON w.RowId = e.WindowsEvidenceId
            CROSS APPLY OPENJSON(CASE WHEN ISJSON(w.Content) = 1 THEN w.Content END, '$.CatalogReferences')
                WITH (InstalledKb nvarchar(64), SupersededKb nvarchar(64), UpdateId uniqueidentifier, ObservedAt datetimeoffset) r
            WHERE c.DeviceId = {owner.DeviceId} AND c.SourceId = {sourceId} AND f.PackageKey = {product}
              AND e.AgentId = {owner.AgentId} AND e.DeviceGeneration = {owner.DeviceGeneration}
              AND r.ObservedAt > {now.AddHours(-23)} AND r.ObservedAt <= {now}
              AND r.InstalledKb IN (SELECT [value] FROM OPENJSON({missing}))
              AND r.SupersededKb IS NOT NULL AND r.UpdateId IS NOT NULL
            """).ToArrayAsync(token);
        if (prior.Length == 0 || prior.Length > remaining) return batch;

        List<WindowsCatalogEvidence> combined = [.. batch.Evidence];
        foreach (IGrouping<string, WindowsCatalogReference> group in prior.GroupBy(x => x.InstalledKb, StringComparer.Ordinal))
        {
            WindowsCatalogReference first = group.First();
            if (group.Any(x => x.UpdateId != first.UpdateId || x.ObservedAt != first.ObservedAt)) continue;
            combined.Add(new(product, first.InstalledKb, first.UpdateId.ToString("D"), first.ObservedAt,
                group.Select(x => x.SupersededKb).ToArray()));
        }
        return batch with { Evidence = combined };
    }
}
