using System.IO.Compression;
using System.Security.Cryptography;

namespace Vigiloom.Resources.AgentPackages;

public sealed class DependencyCache(IConfiguration configuration, IHttpClientFactory clients, ILogger<DependencyCache> logger)
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private sealed record Asset(string Url, string? Sha256 = null)
    {
        internal SemaphoreSlim Gate { get; } = new(1, 1);
    }

    private const string Yara = "https://github.com/VirusTotal/yara/releases/download/v4.6.0/yara-4.6.0-2443-win";
    private readonly Dictionary<string, Asset> assets = new(StringComparer.Ordinal)
    {
        ["yara64.zip"] = new(Yara + "64.zip", "5e7124f173ed442458429ac0f79a4db2c024cc183c595737d477a7575d81e6dc"),
        ["yara32.zip"] = new(Yara + "32.zip", "aa43639d542ca45c9d0c2f589bdf8ecd1c2399c8b0d052c4631354d198a45c52"),
        ["sysmon.zip"] = new("https://download.sysinternals.com/files/Sysmon.zip"),
        ["vc-x64.exe"] = new("https://aka.ms/vc14/vc_redist.x64.exe"),
        ["vc-x86.exe"] = new("https://aka.ms/vc14/vc_redist.x86.exe")
    };

    private readonly string directory = Path.GetFullPath(Path.Combine(AgentInstallerStore.CacheRoot(configuration), "dependencies"));

    internal async Task PrepareWindowsAsync(string rid, CancellationToken token)
    {
        bool x86 = rid.StartsWith("win-x86", StringComparison.Ordinal);
        await Task.WhenAll(PrepareAsync(x86 ? "yara32.zip" : "yara64.zip"), PrepareAsync("sysmon.zip"),
            PrepareAsync(x86 ? "vc-x86.exe" : "vc-x64.exe"));

        async Task PrepareAsync(string name)
        {
            try { await GetAsync(name, token); }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
            {
                // No host needs every tool. Retry a missing asset on demand without blocking the installer.
                logger.LogWarning(error, "Could not prefetch {Name}. Resources will retry if a host needs it.", name);
            }
        }
    }

    public async Task<string?> GetAsync(string name, CancellationToken token)
    {
        if (!assets.TryGetValue(name, out Asset? asset)) return null;
        string path = Path.Combine(directory, Path.GetFileName(new Uri(asset.Url).AbsolutePath));
        await asset.Gate.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(directory);
            if (await IsValidAsync(path, asset, token)) return path;
            string temp = path + "." + Guid.CreateVersion7().ToString("N") + ".download";
            try
            {
                await DownloadAsync(asset.Url, temp, token);
                if (!await IsValidAsync(temp, asset, token))
                    throw new InvalidDataException($"Invalid Agent dependency {name}.");
                File.Move(temp, path, overwrite: true);
                return path;
            }
            finally { File.Delete(temp); }
        }
        finally { asset.Gate.Release(); }
    }

    private async Task DownloadAsync(string url, string path, CancellationToken token)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        using HttpClient client = clients.CreateClient(nameof(DependencyCache));
        using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.EnsureSuccessStatusCode();
        long? length = response.Content.Headers.ContentLength;
        if (length is > MaxBytes || response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Invalid dependency response.");
        await using Stream input = await response.Content.ReadAsStreamAsync(deadline.Token);
        await using FileStream output = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true);
        byte[] buffer = new byte[65536];
        int count;
        while ((count = await input.ReadAsync(buffer, deadline.Token)) > 0)
        {
            if (output.Position + count > MaxBytes) throw new InvalidDataException("Dependency too large.");
            await output.WriteAsync(buffer.AsMemory(0, count), deadline.Token);
        }
        if (length.HasValue && output.Position != length) throw new InvalidDataException("Incomplete dependency.");
    }

    private static async Task<bool> IsValidAsync(string path, Asset asset, CancellationToken token)
    {
        if (!File.Exists(path)) return false;
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 8192, true);
        if (stream.Length is 0 or > MaxBytes) return false;
        if (asset.Sha256 is not null)
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token)) == asset.Sha256;
        // Microsoft publishes rolling builds. The host also verifies Authenticode before executing either binary.
        if (asset.Url.EndsWith(".exe", StringComparison.Ordinal)) return stream.ReadByte() == 'M' && stream.ReadByte() == 'Z';
        try
        {
            using ZipArchive archive = new(stream, ZipArchiveMode.Read);
            return HasExecutable("Sysmon.exe") && HasExecutable("Sysmon64.exe");

            bool HasExecutable(string name) => archive.Entries.Count(entry =>
                string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase)) == 1;
        }
        catch (InvalidDataException) { return false; }
    }
}
