using System.Security.Cryptography;
using System.Text.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.UpdateSecurity;

namespace Vigiloom.Resources.AgentPackages;

/// <summary>Stores administrator-selected installer bundles for offline deployment.</summary>
public sealed class AgentInstallerStore(IConfiguration configuration, GitHubAgentReleases releases, DependencyCache dependencies)
{
    private string DirectoryPath => Path.Combine(CacheRoot(configuration), "installers");

    internal static string CacheRoot(IConfiguration configuration) => configuration["Vigiloom:AgentPackages:CachePath"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vigiloom", "agent-packages");

    private string PathFor(string version, string rid)
    {
        if (!PackageRules.TryVersion(version, out _) || !PackageRules.IsRuntime(rid)) throw new ArgumentException("Invalid Agent version or platform.");
        return Path.Combine(DirectoryPath, $"{version}-{GitHubAgentReleases.InstallerName(rid)}");
    }

    public bool IsCached(string version, string rid)
    {
        string path = PathFor(version, rid);
        return File.Exists(path) && File.Exists(path + ".json");
    }

    public void Remove(string version, string rid)
    {
        string path = PathFor(version, rid);
        if (!Directory.Exists(DirectoryPath)) return;
        File.Delete(path);
        File.Delete(path + ".json");
    }

    public async Task<bool> CacheAsync(string version, string rid, CancellationToken token, Func<bool, int, Task>? progress = null)
    {
        string path = PathFor(version, rid);
        AgentReleaseAsset? asset = await releases.GetInstallerAssetAsync(version, rid, token);
        if (asset is null) return false;
        Directory.CreateDirectory(DirectoryPath);
        string temporary = path + "." + Guid.CreateVersion7().ToString("N") + ".download";
        try
        {
            if (rid.StartsWith("win-", StringComparison.Ordinal))
                await dependencies.PrepareWindowsAsync(rid, token);
            await releases.DownloadInstallerAsync(version, asset, temporary, token, progress);
            File.Move(temporary, path, overwrite: true);
            await File.WriteAllTextAsync(path + ".json", JsonSerializer.Serialize(asset), token);
            return true;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public async Task<Stream?> OpenAsync(string version, string rid, CancellationToken token)
    {
        string? path = PathFor(version, rid);
        if (!File.Exists(path) || !File.Exists(path + ".json")) return null;
        AgentReleaseAsset? asset = JsonSerializer.Deserialize<AgentReleaseAsset>(await File.ReadAllTextAsync(path + ".json", token));
        if (asset is null || !PackageRules.IsHash(asset.Sha256)) return null;
        FileStream? stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try
        {
            byte[]? hash = await SHA256.HashDataAsync(stream, token);
            if (stream.Length != asset.Size || !CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(asset.Sha256)))
            { await stream.DisposeAsync(); return null; }
            stream.Position = 0;
            return stream;
        }
        catch { await stream.DisposeAsync(); throw; }
    }
}
