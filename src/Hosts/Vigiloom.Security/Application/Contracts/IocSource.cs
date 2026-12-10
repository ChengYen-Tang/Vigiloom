namespace Vigiloom.Security.Application.Contracts;

/// <summary>Availability of the reviewed IOC source files, independently of any matcher or YARA rules.</summary>
public enum IocSourceAvailability { Ready, Stale, Disabled, NoActiveRevision, Unavailable }

public sealed record IocSourceSnapshot(IocSourceAvailability Availability, Guid? SourceId, Guid? RevisionId,
    string? ActivationVersion, string? Commit, string? ManifestSha256, int ValidCount, int UnsupportedCount,
    IocSourceFile? Hashes = null, IocSourceFile? Addresses = null);

public sealed record IocSourceFile(string Path, string Sha256, string SourceUrl, string License, string LicenseUrl,
    string LicenseEvidenceUrl, byte[] Content);

/// <summary>
/// Provides reviewed original IOC files, including source comments and attribution. Consumers own parsing,
/// source-context attribution and a final coordinated selection check before publishing results.
/// </summary>
public interface IIocSource
{
    Task<IocSourceSnapshot> GetActiveAsync(CancellationToken cancellationToken);
}
