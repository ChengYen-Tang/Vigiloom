using System.Text;
using Vigiloom.Contracts.Agent.Integrity;

namespace Vigiloom.Agent.Core.Security;

internal static class YaraTargets
{
    // YARA reads --scan-list as wide characters on Windows. A BOM becomes part of the first path.
    private static readonly Encoding ListEncoding = OperatingSystem.IsWindows()
        ? new UnicodeEncoding(bigEndian: false, byteOrderMark: false)
        : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    internal static bool Linked(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return true;
        return false;
    }

    internal static async Task<(long Bytes, int Skipped)> WriteAsync(string root, string[] keys, long limit, string manifest, CancellationToken token)
    {
        long bytes = 0;
        int skipped = 0;
        await using StreamWriter writer = new(manifest, append: false, ListEncoding) { NewLine = "\n" };
        foreach (string key in keys)
        {
            token.ThrowIfCancellationRequested();
            if (!IntegrityKey.IsValid(IntegrityItemKind.File, key)) throw new InvalidDataException("Invalid file identity.");
            string path = root;
            foreach (string part in key[2..].Split('/'))
            {
                string name = Uri.UnescapeDataString(part[1..]);
                if (name.Contains('/') || OperatingSystem.IsWindows() && (name.Contains('\\') || name.Contains(':') || name.EndsWith(' ') || name.EndsWith('.')))
                    throw new InvalidDataException("Invalid file component.");
                path = Path.Combine(path, name);
            }
            try
            {
                FileInfo file = new(path);
                if (!file.Exists || file.Length > limit || Linked(path)) { skipped++; continue; }
                bytes += file.Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; continue; }
            await writer.WriteLineAsync(path.AsMemory(), token);
        }
        return (bytes, skipped);
    }
}
