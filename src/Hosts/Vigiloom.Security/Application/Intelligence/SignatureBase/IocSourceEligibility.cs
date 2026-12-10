using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Intelligence.SignatureBase;

/// <summary>Validates an attributed IOC source subset, without authorizing YARA rules.</summary>
internal static class IocSourceEligibility
{
    internal const string HashPath = "iocs/hash-iocs.txt";
    internal const string C2Path = "iocs/c2-iocs.txt";
    internal const string PolicyVersion = "signature-base-ioc-v1";
    private static readonly string[] LicenseNotices = ["license", "licence", "spdx", "all rights reserved", "non-commercial", "noncommercial",
        "not for commercial", "no redistribution", "do not redistribute", "gpl-", "gpl ", "cc-by", "cc by", "apache-2.0", "bsd-3-clause"];

    internal static async Task<bool> IsEligibleAsync(SecurityAnalysisDbContext db, Guid sourceId, Guid revisionId, CancellationToken token) =>
        await AssessAsync(db, sourceId, revisionId, token) is not null;

    internal static async Task<IocAssessment?> AssessAsync(SecurityAnalysisDbContext db, Guid sourceId, Guid revisionId,
        CancellationToken token, IocAssessment? cached = null)
    {
        Domain.Intelligence.IntelligenceRevision? revision = await db.IntelligenceRevisions.AsNoTracking()
            .Where(x => x.SourceId == sourceId && x.Id == revisionId && !x.Revoked && x.Normalized)
            .Where(x => !db.IntelligenceRevisions.Any(other => other.SourceId == sourceId && other.Digest == x.Digest && other.Revoked) &&
                db.SignatureFiles.Count(file => file.RevisionId == x.Id) == x.RecordCount &&
                !db.SignatureFiles.Any(file => file.RevisionId == x.Id && file.Kind == (int)SignatureFileKind.LicenseEvidence && file.Path.StartsWith("iocs/")))
            .SingleOrDefaultAsync(token);
        if (revision is null || revision.SchemaVersion != SignatureRefresh.SchemaVersion ||
            revision.MappingVersion != SignatureRefresh.MappingVersion || revision.LicenseEvidence != SignatureRefresh.LicenseEvidence ||
            revision.UpstreamVersion.Length != 40 || !revision.UpstreamVersion.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(revision.Artifact), revision.Digest)) return null;

        IOrderedQueryable<SignatureFile> reviewedFiles = db.SignatureFiles.AsNoTracking().Where(x => x.RevisionId == revisionId &&
            (x.Path == "LICENSE" || x.Path == "README.md" || x.Path == HashPath || x.Path == C2Path))
            .OrderBy(x => x.Path);
        if (cached is not null && cached.RevisionId == revision.Id && cached.Commit == revision.UpstreamVersion)
        {
            // The serializable source read proves the current rows still contain the reviewed bytes.
            IocFileFingerprint[] fingerprints = await reviewedFiles.Where(x => x.Digest == x.ContentFingerprint)
                .Select(x => new IocFileFingerprint(x.Path, x.Kind, x.Digest)).ToArrayAsync(token);
            if (cached.Matches(fingerprints)) return cached;
        }

        ReviewedIocFile[] files = await reviewedFiles.Select(x => new ReviewedIocFile(x.Path, x.Kind, x.Content, x.Digest)).ToArrayAsync(token);
        if (files.Length != 4) return null;
        HashSet<string> indicators = new(StringComparer.OrdinalIgnoreCase);
        int unsupported = 0;
        int hashCount = 0;
        int c2Count = 0;
        ReviewedIocFile? hashes = null;
        ReviewedIocFile? addresses = null;
        using IncrementalHash digestBuilder = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digestBuilder.AppendData(Encoding.UTF8.GetBytes(PolicyVersion + "\0" + revision.UpstreamVersion));
        foreach (ReviewedIocFile file in files)
        {
            byte[]? digest = SHA256.HashData(file.Content);
            if (!CryptographicOperations.FixedTimeEquals(digest, file.Digest)) return null;
            if (file.Path == "LICENSE" && (file.Kind != (int)SignatureFileKind.LicenseEvidence || Convert.ToHexStringLower(digest) != SignatureArchive.LicenseHash)) return null;
            if (file.Path == "README.md" && (file.Kind != (int)SignatureFileKind.LicenseEvidence || Convert.ToHexStringLower(digest) != SignatureArchive.ReadmeHash)) return null;
            if (file.Path is HashPath or C2Path)
            {
                if (file.Kind != (int)SignatureFileKind.Ioc) return null;
                try
                {
                    string text = IocParser.Decode(file.Content);
                    if (ContainsLicenseNotice(file.Path, text)) return null;
                    int before = indicators.Count;
                    foreach (IocLine entry in IocParser.ParseText(file.Path, text))
                        if (entry.Reason is null) indicators.Add(entry.Kind + ":" + entry.Value); else unsupported++;
                    if (file.Path == HashPath)
                    {
                        hashes = file;
                        hashCount = indicators.Count - before;
                    }
                    else
                    {
                        addresses = file;
                        c2Count = indicators.Count - before;
                    }
                }
                catch (InvalidDataException) { return null; }
            }
            digestBuilder.AppendData(Encoding.UTF8.GetBytes(file.Path + "\0"));
            digestBuilder.AppendData(digest);
        }
        int valid = indicators.Count;
        if (valid == 0 || hashes is null || addresses is null || !files.Any(x => x.Path == "LICENSE") ||
            !files.Any(x => x.Path == "README.md")) return null;
        Span<byte> counts = stackalloc byte[16];
        BinaryPrimitives.WriteInt32BigEndian(counts, valid);
        BinaryPrimitives.WriteInt32BigEndian(counts[4..], unsupported);
        BinaryPrimitives.WriteInt32BigEndian(counts[8..], hashCount);
        BinaryPrimitives.WriteInt32BigEndian(counts[12..], c2Count);
        digestBuilder.AppendData(counts);
        return new(revision.Id, valid, unsupported, hashCount, c2Count, Convert.ToHexStringLower(digestBuilder.GetHashAndReset()),
            revision.UpstreamVersion, hashes, addresses, files.Select(x => new IocFileFingerprint(x.Path, x.Kind, x.Digest)).ToArray());
    }

    // Repository terms govern IOC data. A new explicit licensing notice needs review; normal attribution is preserved.
    private static bool ContainsLicenseNotice(string path, string text)
    {
        int offset = 0;
        while (offset < text.Length)
        {
            ReadOnlySpan<char> trimmed = IocParser.ReadLine(text, ref offset).TrimStart();
            if (!trimmed.StartsWith("#", StringComparison.Ordinal))
            {
                int separator = path == HashPath ? trimmed.IndexOf(';') : -1;
                if (separator < 0) continue;
                trimmed = trimmed[(separator + 1)..];
            }
            foreach (string? notice in LicenseNotices)
                if (trimmed.Contains(notice, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

internal sealed record IocAssessment(Guid RevisionId, int ValidCount, int UnsupportedCount, int HashCount, int C2Count,
    string ManifestSha256, string Commit, ReviewedIocFile Hashes, ReviewedIocFile Addresses, IocFileFingerprint[] Fingerprints)
{
    internal bool Matches(IocFileFingerprint[] current)
    {
        if (current.Length != Fingerprints.Length) return false;
        for (int index = 0; index < current.Length; index++)
        {
            IocFileFingerprint expected = Fingerprints[index];
            IocFileFingerprint actual = current[index];
            if (expected.Path != actual.Path || expected.Kind != actual.Kind ||
                !CryptographicOperations.FixedTimeEquals(expected.Digest, actual.Digest)) return false;
        }
        return true;
    }
}

internal sealed record IocFileFingerprint(string Path, int Kind, byte[] Digest);

internal sealed record ReviewedIocFile(string Path, int Kind, byte[] Content, byte[] Digest);
