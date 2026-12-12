using System.Net;
using System.Text.RegularExpressions;

namespace Vigiloom.Contracts.Publishing;

/// <summary>The explicit, fixed safety policy available before configurable templates are installed.</summary>
public static partial class PublicationPolicy
{
    public const string BaselineVersion = "baseline-v1";
    public const string TemplateVersion = "template-v1";
    public const string ServiceHistoryVersion = "service-history-v1";
    public const string ServiceHistoryDetailsVersion = "service-history-v2";
    public const int MaximumNameLength = 256;
    private const int MaximumAddressChecks = 2048;

    /// <summary>Checks a resource name before it is published without literal IPv4 or IPv6 addresses.</summary>
    public static bool TryValidateName(string? value, out string name)
    {
        name = value?.Trim() ?? string.Empty;
        if (name.Length is 0 or > MaximumNameLength || name.Any(char.IsControl)) return false;
        if (IPAddress.TryParse(name, out _)) return false;
        foreach (Match match in IntegerAddressCandidates().Matches(name))
            if (IPAddress.TryParse(match.ValueSpan, out _)) return false;
        int checks = 0;
        foreach (Match match in AddressCharacters().Matches(name))
        {
            ReadOnlySpan<char> candidate = match.ValueSpan;
            if (candidate.Length >= 7 && IPAddress.TryParse(candidate, out _)) return false;
            if (!candidate.Contains(':') && !candidate.Contains('.')) continue;
            // A name can contain an address without separators (for example, "router10.0.0.1").
            // Names are bounded, so looking at candidate substrings cannot grow with request size.
            for (int start = 0; start < candidate.Length; start++)
                for (int length = 2; length <= candidate.Length - start; length++)
                {
                    // An anonymous page may validate many saved names. Bound substring work and
                    // fail closed instead of accepting an address after abandoning the scan.
                    if (++checks > MaximumAddressChecks) return false;
                    ReadOnlySpan<char> segment = candidate.Slice(start, length);
                    if (!segment.Contains(':') && !segment.Contains('.')) continue;
                    if (IPAddress.TryParse(segment, out _)) return false;
                }
        }
        return true;
    }

    [GeneratedRegex("[0-9a-fA-FxX:.%]+", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex AddressCharacters();

    [GeneratedRegex("0[xX][0-9a-fA-F]{1,8}|[0-9]{7,10}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex IntegerAddressCandidates();
}

/// <summary>Explicit administrative publication change with an optimistic concurrency token.</summary>
public sealed record PublicationChange(bool Public, string? PolicyVersion, string? Version, Guid? TemplateId = null, string? TemplateVersion = null);

/// <summary>Current non-secret publication configuration for an administrator.</summary>
public sealed record PublicationSettings(Guid Id, bool Public, string? PolicyVersion, string Version, Guid? TemplateId = null, string? TemplateVersion = null, bool? HistoryReady = null);

/// <summary>Preview data for an administrator; it contains no internal addresses.</summary>
public sealed record PublicationPreview(string State, double? LatencyMilliseconds, DateTimeOffset? ObservedAt = null);

public enum PublicationSaveStatus { Updated, Invalid, Conflict, NotFound }
public sealed record PublicationSaveResult(PublicationSaveStatus Status, PublicationSettings? Settings = null);

public interface IPublicationClient
{
    Task<PublicationSettings?> GetAsync(string kind, Guid id, CancellationToken token);
    Task<PublicationPreview?> PreviewAsync(string kind, Guid id, CancellationToken token);
    Task<PublicDeviceHistory?> PublishedDeviceHistoryAsync(Guid id, DateTimeOffset from, DateTimeOffset to, CancellationToken token);
    Task<PublicationTemplatePage> TemplatesAsync(int page, CancellationToken token);
    Task<PublicationTemplateItem?> TemplateAsync(Guid id, CancellationToken token);
    Task<PublicationTemplateItem?> DefaultTemplateAsync(CancellationToken token);
    Task<TemplateOperationResult<PublicationImpact>> TemplateImpactAsync(Guid id, int page, CancellationToken token);
    Task<TemplateOperationResult<PublicationTemplateItem>> CreateTemplateAsync(CreatePublicationTemplate input, CancellationToken token);
    Task<TemplateOperationResult<PublicationTemplateItem>> SetDefaultTemplateAsync(Guid id, SetDefaultPublicationTemplate input, CancellationToken token);
    Task<TemplateOperationResult<PublicationTemplateUpdatePreview>> PreviewTemplateUpdateAsync(Guid id, PublicationTemplateUpdate input, CancellationToken token);
    Task<TemplateOperationResult<PublicationTemplateItem>> ConfirmTemplateUpdateAsync(Guid id, ConfirmPublicationTemplateUpdate input, CancellationToken token);
    Task<TemplateOperationResult<PublicationTemplateRetirementPreview>> PreviewTemplateRetirementAsync(Guid id, PublicationTemplateRetirement input, CancellationToken token);
    Task<TemplateOperationResult<bool>> ConfirmTemplateRetirementAsync(Guid id, ConfirmPublicationTemplateRetirement input, CancellationToken token);
    Task<PublicationSaveResult> SaveAsync(string kind, Guid id, PublicationChange change, CancellationToken token);
}

/// <summary>A bounded anonymous page; only explicitly published resources are represented.</summary>
public sealed record PublicPage<T>(IReadOnlyList<T> Items, int Page, bool HasMore);

/// <summary>Public Ping data without network addresses or host information.</summary>
public sealed record PublicDevice(Guid Id, string Name, string State, double? LatencyMilliseconds, DateTimeOffset? ObservedAt, bool HasPublicHistory = false, string? UnknownReason = null);

/// <summary>An elapsed five-minute UTC bucket without target or host information.</summary>
public sealed record PublicDeviceHistoryPoint(DateTimeOffset From, double? AverageLatencyMilliseconds);

/// <summary>A bounded preview of latency buckets for the current publication period.</summary>
public sealed record PublicDeviceHistory(IReadOnlyList<PublicDeviceHistoryPoint> Points, DateTimeOffset? AsOf = null);

/// <summary>A public application's simple health state, independent of any host.</summary>
public sealed record PublicService(Guid Id, string Name, string State)
{
    public bool HasPublicHistory { get; init; }
    public bool HasPublicPeriods { get; init; }
}

/// <summary>A UTC daily public health summary without internal target or source details.</summary>
public sealed record PublicHealthDay(DateTimeOffset From, DateTimeOffset To, string State, double? Availability, double Coverage);

/// <summary>A bounded view of a service's explicitly authorized public health history.</summary>
public sealed record PublicServiceHistory(IReadOnlyList<PublicHealthDay> Days);

/// <summary>A public health period; later periods identify a derived health state change, not an incident time.</summary>
public sealed record PublicHealthPeriod(DateTimeOffset From, DateTimeOffset To, string State, bool IsStateChange);

/// <summary>Bounded public health periods evaluated at the indicated UTC time.</summary>
public sealed record PublicServiceHealthPeriods(IReadOnlyList<PublicHealthPeriod> Periods, DateTimeOffset AsOf);

/// <summary>Public-only group counts, never including private members.</summary>
public sealed record PublicGroup(Guid Id, string Name, int DeviceCount, int ServiceCount);

/// <summary>One currently published resource; unavailable events contain no resource data.</summary>
public sealed record PublicStatusUpdate(PublicDevice? Device, PublicService? Service, PublicGroup? Group);
