namespace Vigiloom.Contracts.Vulnerabilities;

/// <summary>Published guidance for an existing finding, separate from the host's assessment.</summary>
public sealed record AdvisoryOverview(string AdvisoryId, string? Title, string? Description, string? Product,
    string? Action, decimal? Cvss, string? Source, bool Imported)
{
    public static string? CveFor(string advisoryId)
    {
        string id = advisoryId.StartsWith("UBUNTU-", StringComparison.Ordinal) ? advisoryId[7..] : advisoryId;
        return id.Length is >= 13 and <= 28 && id.StartsWith("CVE-", StringComparison.Ordinal) && id[8] == '-' &&
            !id.AsSpan(4, 4).ContainsAnyExceptInRange('0', '9') && !id.AsSpan(9).ContainsAnyExceptInRange('0', '9') ? id : null;
    }
}
