using System.Runtime.Versioning;
using Vigiloom.Agent.Core.Inventory;

namespace Vigiloom.Agent.Platforms.Linux.Inventory;

/// <summary>Reads the RPM database; other package ecosystems are separate sources.</summary>
public static class RpmReader
{
    [SupportedOSPlatform("linux")]
    public static Task<InventoryReadResult<InstalledSoftware>> ReadAsync(CancellationToken token) =>
        PackageCommand.ReadAsync<InstalledSoftware>("/usr/bin/rpm", ["-qa", "--qf", "%{NAME}\t%{EPOCHNUM}:%{VERSION}-%{RELEASE}\t%{ARCH}\t%{VENDOR}\n"], Parse, token);

    internal static (PackageCommand.LineStatus Status, InstalledSoftware? Item) Parse(string line)
    {
        ReadOnlySpan<char> text = line;
        Span<Range> columns = stackalloc Range[5];
        return text.Split(columns, '\t') == 4
            ? PackageFields.Read(text, columns[..4], 0, true)
            : (PackageCommand.LineStatus.Invalid, null);
    }
}
