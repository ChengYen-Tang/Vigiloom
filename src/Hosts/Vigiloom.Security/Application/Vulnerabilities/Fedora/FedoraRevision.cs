using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text.Json;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities.Fedora;

internal static class FedoraRevision
{
    internal const string Matcher = "fedora-rpm-v1";
    internal const string Schema = "fedora-updateinfo-v1";
    internal const string License = "Fedora repository updateinfo metadata. Rights retained by the respective publishers.";

    internal static async Task<FedoraCatalog?> LoadAsync(SecurityAnalysisDbContext db, string key, Guid source, Guid revision, CancellationToken token)
    {
        IntelligenceRevision? row = await db.IntelligenceRevisions.AsNoTracking().SingleOrDefaultAsync(x =>
            x.SourceId == source && x.Id == revision && x.Normalized && !x.Revoked && x.ContentPurgedAt == null &&
            x.SchemaVersion == Schema && x.MappingVersion == Matcher && x.LicenseEvidence == License, token);
        if (row is null || !SHA256.HashData(row.Artifact).AsSpan().SequenceEqual(row.Digest)) return null;
        FedoraCatalog? catalog = JsonSerializer.Deserialize<FedoraCatalog>(row.Artifact);
        return catalog?.Key == key && catalog.Advisories.Length == row.RecordCount && row.RecordCount > 0 ? catalog : null;
    }

    internal static Task<bool> EligibleAsync(SecurityAnalysisDbContext db, Guid source, Guid revision, CancellationToken token) =>
        db.IntelligenceRevisions.AsNoTracking().AnyAsync(x => x.SourceId == source && x.Id == revision && x.Normalized &&
            !x.Revoked && x.ContentPurgedAt == null && x.SchemaVersion == Schema && x.MappingVersion == Matcher &&
            x.LicenseEvidence == License && x.RecordCount > 0, token);
}
