using Vigiloom.Security.Application.Detection;

namespace Vigiloom.Security.Application.Contracts;

/// <summary>Availability of the reviewed IOC source files, independently of any matcher or YARA rules.</summary>
public enum IocSourceAvailability { Ready, Stale, Disabled, NoActiveRevision, Unavailable }

public sealed record IocSourceSnapshot(IocSourceAvailability Availability, Guid? SourceId, Guid? RevisionId,
    string? ActivationVersion, string? Commit, string? ManifestSha256, int ValidCount, int UnsupportedCount,
    IocSourceFile? Hashes = null, IocSourceFile? Addresses = null)
{
    internal Lazy<IocMatcher>? Matcher { get; init; }
}

public sealed record IocSourceFile(string Path, string Sha256, string SourceUrl, string License, string LicenseUrl,
    string LicenseEvidenceUrl, byte[] Content);

/// <summary>
/// Provides reviewed IOC files with their source comments and attribution. Detection consumers coordinate
/// a final selection check before publishing results.
/// </summary>
public interface IIocSource
{
    Task<IocSourceSnapshot> GetActiveAsync(CancellationToken cancellationToken);

    internal Task<IocSourceSnapshot> GetActiveForMatchingAsync(CancellationToken cancellationToken) => GetActiveAsync(cancellationToken);
}
