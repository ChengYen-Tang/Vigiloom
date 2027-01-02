using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Vulnerabilities;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities;

internal sealed class AdvisoryReader(IDbContextFactory<SecurityAnalysisDbContext> contexts, TimeProvider clock,
    IKevCatalog kev, ILogger logger, AdvisoryCatalogCache? catalogs = null)
{
    private sealed record Reference(Guid SourceId, Guid RevisionId, string Key, string AdvisoryId, string? SourcePackage);

    internal async Task<AdvisoryOverview?> ReadAsync(InventoryOwner owner, Guid findingId, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        Reference? entry = await (from finding in db.VulnerabilityFindings.AsNoTracking()
            join coverage in db.VulnerabilityCoverage on new { finding.DeviceId, finding.SourceId } equals new { coverage.DeviceId, coverage.SourceId }
            join source in db.IntelligenceSources on finding.SourceId equals source.Id
            join evaluation in db.VulnerabilityEvaluations on new { FindingId = finding.Id, RunId = finding.LastEvidenceRunId ?? finding.LastRunId }
                equals new { evaluation.FindingId, evaluation.RunId }
            where finding.DeviceId == owner.DeviceId && finding.Id == findingId && finding.LastRunId == coverage.RunId &&
                db.IntelligenceActivations.Any(a => a.SourceId == source.Id && a.RevisionId == coverage.RevisionId) &&
                coverage.AgentId == owner.AgentId && coverage.DeviceGeneration == owner.DeviceGeneration && source.Enabled
            select new Reference(source.Id, coverage.RevisionId, source.Key, finding.AdvisoryId, evaluation.SourcePackage)).SingleOrDefaultAsync(token);
        if (entry is null) return null;

        string? cve = AdvisoryOverview.CveFor(entry.AdvisoryId);
        AdvisoryText? vendor = null;
        try
        {
            if (entry.Key == MsrcSnapshotStage.SourceKey && cve is not null)
            {
                MsrcCandidateResult result = await new MsrcCandidateLookup(contexts, clock)
                    .FindAsync(entry.SourceId, entry.RevisionId, [cve], token, overviewFor: cve);
                if (result.Status == MsrcCandidateStatus.Ready)
                    vendor = result.Items.Where(x => !x.Document.DuplicateAdvisoryIds.Contains(cve))
                        .MaxBy(x => x.Document.ModifiedAt)?.Advisory.Overview;
            }
            else if (entry.Key == UbuntuRevisionStage.SourceKey)
                vendor = await ReadUbuntuAsync(db, entry, token);
            else if (entry.Key == DebianRevisionStage.SourceKey || entry.Key.StartsWith("fedora-", StringComparison.Ordinal))
                vendor = await AdvisoryCatalogCache.ReadAsync(catalogs, db, entry.Key, entry.SourceId, entry.RevisionId,
                    entry.SourcePackage, entry.AdvisoryId, token);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or JsonException or DbException)
        {
            token.ThrowIfCancellationRequested();
            logger.LogWarning(ex, "Could not read the stored advisory text for {AdvisoryId}.", entry.AdvisoryId);
        }

        KevEntry? guidance = null;
        bool imported = false;
        if (cve is not null)
        {
            try
            {
                if (await kev.GetActiveAsync(token) is { Availability: KevAvailability.Ready, SourceId: Guid sourceId,
                    RevisionId: Guid revisionId, ActivationVersion: string version })
                {
                    KevLookupResult result = await kev.FindCurrentAsync(sourceId, revisionId, version, [cve], token);
                    if (result.Availability == KevAvailability.Ready)
                    {
                        guidance = result.Entries.FirstOrDefault(x => x.CveId == cve);
                        imported = guidance is not null && result.Origin == "administrator-import-unverified";
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or DbException or DbUpdateException)
            {
                token.ThrowIfCancellationRequested();
                logger.LogWarning(ex, "Could not read KEV guidance for {AdvisoryId}.", entry.AdvisoryId);
            }
        }
        string? sourceName = vendor?.Title is null && vendor?.Description is null && vendor?.Cvss is null ? null : entry.Key switch
        {
            MsrcSnapshotStage.SourceKey => "Microsoft",
            UbuntuRevisionStage.SourceKey => "Ubuntu",
            DebianRevisionStage.SourceKey => "Debian",
            _ => "Fedora"
        };
        if (guidance is not null) sourceName = sourceName is null ? "CISA KEV" : sourceName + " · CISA KEV";
        return new(entry.AdvisoryId, vendor?.Title ?? guidance?.VulnerabilityName, vendor?.Description ?? guidance?.Description,
            guidance?.Product, guidance?.RequiredAction, vendor?.Cvss, sourceName, imported);
    }

    private async Task<AdvisoryText?> ReadUbuntuAsync(SecurityAnalysisDbContext db, Reference entry, CancellationToken token)
    {
        if (!await UbuntuRevisionEligibility.IsPublishableAsync(db, entry.SourceId, entry.RevisionId, clock.GetUtcNow(), token)) return null;
        Domain.Intelligence.UbuntuDocument? row = await (from member in db.UbuntuRevisionDocuments.AsNoTracking()
            join document in db.UbuntuDocuments on new { member.Digest, member.MappingVersion, member.AdvisoryId }
                equals new { document.Digest, document.MappingVersion, document.AdvisoryId }
            where member.RevisionId == entry.RevisionId && member.AdvisoryId == entry.AdvisoryId && document.WithdrawnAt == null
            select document).SingleOrDefaultAsync(token);
        if (row is null) return null;
        byte[] bytes = await UbuntuCandidates.ExpandAsync(row.Compressed, row.OriginalLength, row.Digest, token);
        using JsonDocument json = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        JsonElement root = json.RootElement;
        return AdvisoryText.Text(root, "id", 128) == entry.AdvisoryId ?
            new(AdvisoryText.Text(root, "summary", 512), AdvisoryText.Text(root, "details", 4096)) : null;
    }
}
