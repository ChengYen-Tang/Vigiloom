using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Resources.AgentPackages;

internal static class BundlePayload
{
    // The outer archive has already been checked against GitHub. Only copy the
    // expected ZIP to a caller-owned path, never extract installer paths here.
    internal static async Task<AgentReleaseAsset> ExtractAsync(Stream bundle, string rid, string path, CancellationToken token)
    {
        string name = $"agent-{rid}.zip";
        await using FileStream output = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true);
        if (rid.StartsWith("win-", StringComparison.Ordinal))
        {
            using ZipArchive archive = new(bundle, ZipArchiveMode.Read, leaveOpen: true);
            ZipArchiveEntry? entry = archive.GetEntry(name);
            if (entry is null || archive.Entries.Count(item => item.FullName == name) != 1)
                throw new InvalidDataException("Expected one Agent update ZIP in the installer.");
            await using Stream input = await entry.OpenAsync(token);
            await input.CopyToAsync(output, token);
        }
        else
        {
            await using GZipStream gzip = new(bundle, CompressionMode.Decompress, leaveOpen: true);
            await using TarReader reader = new(gzip);
            bool found = false;
            while (await reader.GetNextEntryAsync(cancellationToken: token) is { } entry)
            {
                if (entry.Name != name && entry.Name != "./" + name) continue;
                if (found || entry.EntryType != TarEntryType.RegularFile || entry.DataStream is null)
                    throw new InvalidDataException("Invalid Agent update ZIP entry.");
                found = true;
                await entry.DataStream.CopyToAsync(output, token);
            }
            if (!found) throw new InvalidDataException("Missing Agent update ZIP in the installer.");
        }

        output.Position = 0;
        using ZipArchive update = new(output, ZipArchiveMode.Read, leaveOpen: true);
        string extension = rid.StartsWith("win-", StringComparison.Ordinal) ? ".exe" : "";
        if (update.GetEntry("Vigiloom.Agent" + extension) is not { Length: > 0 } ||
            update.GetEntry("updater/Vigiloom.Updater" + extension) is not { Length: > 0 })
            throw new InvalidDataException("Missing Agent or Updater in the update ZIP.");
        output.Position = 0;
        return new AgentReleaseAsset(rid, output.Length, Convert.ToHexStringLower(await SHA256.HashDataAsync(output, token)));
    }
}
