using Vigiloom.Agent.Core.Inventory;
using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Agent.Platforms.Linux.Inventory;

internal static class PackageFields
{
    internal static (PackageCommand.LineStatus, InstalledSoftware?) Read(
        ReadOnlySpan<char> line, ReadOnlySpan<Range> columns, int name, bool multiVersion)
    {
        foreach (Range column in columns)
        {
            ReadOnlySpan<char> value = line[column];
            if (value.Length > InventoryChunkCodec.MaximumEntryTextLength) return (PackageCommand.LineStatus.Invalid, null);
            foreach (char character in value)
                if (char.IsControl(character)) return (PackageCommand.LineStatus.Invalid, null);
        }

        ReadOnlySpan<char> package = line[columns[name]];
        ReadOnlySpan<char> version = line[columns[name + 1]];
        ReadOnlySpan<char> architecture = line[columns[name + 2]];
        ReadOnlySpan<char> supplier = line[columns[name + 3]];
        if (package.IsWhiteSpace() || version.IsWhiteSpace() || architecture.IsWhiteSpace() ||
            architecture.Length > InventoryChunkCodec.MaximumArchitectureLength)
            return (PackageCommand.LineStatus.Invalid, null);
        // RPM supports multiple versions of the same package and architecture concurrently.
        if (multiVersion && package.Length + architecture.Length + version.Length + 2 > InventoryChunkCodec.MaximumEntryTextLength)
            return (PackageCommand.LineStatus.Invalid, null);
        string packageName = package.ToString();
        string key = multiVersion ? $"{package}:{architecture}:{version}" : packageName;
        return (PackageCommand.LineStatus.Installed, new(key, packageName, version.ToString(),
            supplier.IsWhiteSpace() || supplier.SequenceEqual("(none)") ? null : supplier.ToString(), architecture.ToString()));
    }
}
