using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Vigiloom.Security.Application.Vulnerabilities.Fedora;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Vulnerabilities;

/// <summary>Debian and Fedora store whole catalogs. Share only their display text, never host assessments.</summary>
public sealed class AdvisoryCatalogCache : IDisposable
{
    private readonly MemoryCache entries = new(new MemoryCacheOptions { SizeLimit = 64 * 1024 * 1024 });
    private readonly SemaphoreSlim loading = new(1, 1);

    private sealed class Catalog : Dictionary<(string? Package, string Id), AdvisoryText>;

    internal static async Task<AdvisoryText?> ReadAsync(AdvisoryCatalogCache? cache, SecurityAnalysisDbContext db,
        string key, Guid source, Guid revision, string? package, string id, CancellationToken token)
    {
        bool debian = key == DebianRevisionStage.SourceKey;
        if (!await db.IntelligenceRevisions.AsNoTracking().AnyAsync(x => x.Id == revision && x.SourceId == source &&
            x.Normalized && !x.Revoked && x.ContentPurgedAt == null &&
            db.IntelligenceActivations.Any(a => a.SourceId == source && a.RevisionId == revision) &&
            !db.IntelligenceRevisions.Any(y => y.SourceId == source && y.Digest == x.Digest && y.Revoked), token)) return null;
        (string? Package, string Id) lookup = (debian ? package : null, id);
        if (cache is null) return (await LoadAsync()).GetValueOrDefault(lookup);
        if (cache.entries.Get<Catalog>(revision) is { } ready) return ready.GetValueOrDefault(lookup);
        await cache.loading.WaitAsync(token);
        try
        {
            if (cache.entries.Get<Catalog>(revision) is { } shared) return shared.GetValueOrDefault(lookup);
            Catalog catalog = await LoadAsync();
            long size = 1 + catalog.Sum(pair => 192L + 2L * ((pair.Key.Package?.Length ?? 0) + pair.Key.Id.Length +
                (pair.Value.Title?.Length ?? 0) + (pair.Value.Description?.Length ?? 0)));
            cache.entries.Set(revision, catalog, new MemoryCacheEntryOptions
                { Size = size, SlidingExpiration = TimeSpan.FromMinutes(20) });
            return catalog.GetValueOrDefault(lookup);
        }
        finally { cache.loading.Release(); }

        async Task<Catalog> LoadAsync()
        {
            Catalog result = new();
            if (debian)
            {
                if (!await DebianRevisionEligibility.IsEligibleAsync(db, source, revision, token)) return result;
                Domain.Intelligence.IntelligenceRevision row = await db.IntelligenceRevisions.AsNoTracking()
                    .SingleAsync(x => x.Id == revision, token);
                if (!SHA256.HashData(row.Artifact).AsSpan().SequenceEqual(row.Digest)) throw new InvalidDataException();
                ReadDebian(row.Artifact, result, token);
            }
            else if (await FedoraRevision.LoadAsync(db, key, source, revision, token) is { } fedora)
            {
                foreach (FedoraAdvisory advisory in fedora.Advisories)
                    result[(null, advisory.Id)] = new(advisory.Title, advisory.Description);
            }
            return result;
        }
    }

    private static void ReadDebian(byte[] content, Catalog result, CancellationToken token)
    {
        Utf8JsonReader reader = new(content, new JsonReaderOptions { MaxDepth = 32 });
        string? package = null, advisory = null;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            switch (reader.CurrentDepth)
            {
                case 1:
                    token.ThrowIfCancellationRequested();
                    package = reader.GetString();
                    break;
                case 2:
                    advisory = reader.GetString();
                    break;
                case 3:
                    if (reader.ValueTextEquals("description"u8) && reader.Read() && reader.TokenType == JsonTokenType.String &&
                        package is not null && advisory is not null && AdvisoryText.Clean(reader.GetString(), 4096) is string description)
                        result[(package, advisory)] = new(null, description);
                    else reader.Skip();
                    break;
            }
        }
    }

    public void Dispose()
    {
        entries.Dispose();
        loading.Dispose();
    }
}
