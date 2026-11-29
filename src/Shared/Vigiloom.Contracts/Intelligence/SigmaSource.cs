namespace Vigiloom.Contracts.Intelligence;

/// <summary>Availability of an attributed source subset; this does not imply detection coverage.</summary>
public enum SigmaAvailability { Ready, Stale, Disabled, NoActiveRevision, Unavailable, SelectionChanged }

public sealed record SigmaSnapshot(SigmaAvailability Availability, Guid? SourceId, Guid? RevisionId,
    string? ActivationVersion, string? Commit, string? ManifestSha256, int IncludedCount, int ExcludedCount);

public sealed record SigmaSourceRule(string Path, string Title, string? Id, string Author, string License,
    string LicenseUrl, string SourceUrl, string Sha256);

public sealed record SigmaSourcePage(SigmaAvailability Availability, IReadOnlyList<SigmaSourceRule> Rules, string? NextPath);
public sealed record SigmaSourceContent(SigmaAvailability Availability, SigmaSourceRule? Rule, byte[]? Content);
public sealed record SigmaSourceContentPage(SigmaAvailability Availability, IReadOnlyList<SigmaSourceContent> Rules, string? NextPath);

