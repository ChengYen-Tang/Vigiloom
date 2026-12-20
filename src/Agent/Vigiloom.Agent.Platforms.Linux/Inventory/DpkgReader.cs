using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Inventory;

namespace Vigiloom.Agent.Platforms.Linux.Inventory;

/// <summary>Reads dpkg's installed package view; packages outside dpkg are a separate source.</summary>
public static class DpkgReader
{
    [SupportedOSPlatform("linux")]
    public static Task<InventoryReadResult<InstalledSoftware>> ReadAsync(CancellationToken token) =>
        PackageCommand.ReadAsync<InstalledSoftware>("/usr/bin/dpkg-query",
            ["-W", "-f=${db:Status-Abbrev}\t${binary:Package}\t${Version}\t${Architecture}\t${Maintainer}\t${source:Package}\t${source:Version}\n"], Parse, token);

    internal static (PackageCommand.LineStatus Status, InstalledSoftware? Item) Parse(string line)
    {
        ReadOnlySpan<char> text = line;
        Span<Range> columns = stackalloc Range[8];
        if (text.Split(columns, '\t') != 7) return (PackageCommand.LineStatus.Invalid, null);
        ReadOnlySpan<char> status = text[columns[0]];
        if (status.Length != 3) return (PackageCommand.LineStatus.Invalid, null);
        if (!"uihrp".Contains(status[0]) || status[2] != ' ') return (PackageCommand.LineStatus.Invalid, null);
        if (status[1] is 'n' or 'c') return (PackageCommand.LineStatus.NotInstalled, null);
        if (status[1] != 'i') return (PackageCommand.LineStatus.Invalid, null);
        (PackageCommand.LineStatus result, InstalledSoftware? item) = PackageFields.Read(text, columns[..7], 1, false);
        if (result != PackageCommand.LineStatus.Installed || item is null) return (result, item);
        // Missing source metadata remains unknown; package-name equality does not prove provenance.
        ReadOnlySpan<char> source = text[columns[5]];
        ReadOnlySpan<char> sourceVersion = text[columns[6]];
        return (result, item with { SourcePackageName = source.IsWhiteSpace() ? null : source.ToString(),
            SourcePackageVersion = sourceVersion.IsWhiteSpace() ? null : sourceVersion.ToString() });
    }
}
