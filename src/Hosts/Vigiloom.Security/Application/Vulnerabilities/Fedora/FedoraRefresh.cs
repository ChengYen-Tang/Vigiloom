using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using Microsoft.EntityFrameworkCore;
using SharpCompress.Compressors.ZStandard;
using Vigiloom.Security.Application.Intelligence;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities.Fedora;

internal sealed class FedoraRefresh(IDbContextFactory<SecurityAnalysisDbContext> contexts, IHttpClientFactory clients,
    TimeProvider clock, IntelligencePublication publication)
{
    internal async Task RefreshAsync(FedoraTarget target, CancellationToken token)
    {
        IntelligenceSource source = await EnsureAsync(target.Key, token);
        if (!source.Enabled || !IntelligenceRefresh.IsDue(source, clock.GetUtcNow())) return;
        await using IntelligenceRefreshLease? lease = await IntelligenceRefreshLease.TryAcquireAsync(contexts, source.Id, token);
        if (lease is null) return;
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        source = await db.IntelligenceSources.AsNoTracking().SingleAsync(x => x.Id == source.Id, token);
        if (!source.Enabled || !IntelligenceRefresh.IsDue(source, clock.GetUtcNow())) return;
        VendorRefreshStatus.PublicationSnapshot before = await VendorRefreshStatus.CaptureAsync(contexts, source, token);
        FedoraCatalog catalog;
        try
        {
            using HttpClient client = clients.CreateClient(IntelligenceHttp.FedoraClientName);
            client.Timeout = TimeSpan.FromMinutes(3);
            catalog = await new FedoraFeed(client).DownloadAsync(target, source.MaximumBytes, source.MaximumRecords, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or IOException or InvalidDataException or XmlException or ZstdException or OperationCanceledException)
        {
            await VendorRefreshStatus.UpdateAsync(contexts, clock, source, "Fedora repository download or validation failed.", null, token);
            return;
        }

        if (!await lease.VerifyHeldAsync(token)) return;
        byte[] artifact = JsonSerializer.SerializeToUtf8Bytes(catalog);
        byte[] digest = SHA256.HashData(artifact);
        IntelligenceRevision? revision = await db.IntelligenceRevisions.SingleOrDefaultAsync(x => x.SourceId == source.Id &&
            x.Digest == digest && x.MappingVersion == FedoraRevision.Matcher, token);
        if (revision is { Revoked: true })
        {
            await VendorRefreshStatus.UpdateAsync(contexts, clock, source, "Fedora revision was revoked.", null, token);
            return;
        }
        if (revision is null)
        {
            revision = new()
            {
                SourceId = source.Id, Digest = digest, UpstreamVersion = Convert.ToHexStringLower(digest),
                RetrievedAt = clock.GetUtcNow(), Artifact = artifact, RecordCount = catalog.Advisories.Length,
                SchemaVersion = FedoraRevision.Schema, MappingVersion = FedoraRevision.Matcher,
                LicenseEvidence = FedoraRevision.License, Normalized = true
            };
            db.IntelligenceRevisions.Add(revision);
        }
        else if (revision.ContentPurgedAt is not null)
        {
            revision.Artifact = artifact;
            revision.ContentPurgedAt = null;
            revision.Normalized = true;
        }
        await db.SaveChangesAsync(token);
        if (await VendorRefreshStatus.UpdateAsync(contexts, clock, source, null, revision.Id, token))
            await VendorRefreshStatus.PublishAsync(contexts, publication, source.Id, revision.Id, before, token);
    }

    private async Task<IntelligenceSource> EnsureAsync(string key, CancellationToken token)
    {
        await using SecurityAnalysisDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        IntelligenceSource? source = await db.IntelligenceSources.FromSql($"SELECT * FROM [security].[IntelligenceSources] WITH (UPDLOCK, HOLDLOCK) WHERE [Key] = {key}").SingleOrDefaultAsync(token);
        if (source is null)
        {
            source = new() { Key = key, Enabled = true, MaximumRecords = 500000 };
            db.IntelligenceSources.Add(source);
            await db.SaveChangesAsync(token);
        }
        await tx.CommitAsync(token);
        return source;
    }
}
