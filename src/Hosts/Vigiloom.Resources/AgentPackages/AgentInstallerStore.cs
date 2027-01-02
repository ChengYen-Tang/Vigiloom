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
        AgentReleaseAsset? asset = await releases.GetInstallerAssetAsync(version, rid, token);
        if (asset is null) return false;
        await CacheAsync(version, asset, token, progress);
        return true;
    }

    internal async Task CacheAsync(string version, AgentReleaseAsset asset, CancellationToken token, Func<bool, int, Task>? progress,
        Func<AgentReleaseAsset, string, Task>? import = null)
    {
        string rid = asset.RuntimeIdentifier;
        string path = PathFor(version, rid);
        Directory.CreateDirectory(DirectoryPath);
        await using FileStream guard = await ExclusiveLocalLock.AcquireAsync(Path.Combine(DirectoryPath, rid + ".lock"), token);
        AgentReleaseAsset? cached = await MetadataAsync(version, rid, token);
        if (cached is not null)
        {
            if (cached.Size != asset.Size || cached.Sha256 != asset.Sha256)
                throw new InvalidOperationException("The installer changed for an existing version.");
            await using Stream? existing = await OpenVerifiedAsync(version, asset, token);
            if (existing is not null)
            {
                if (import is not null) await ImportAsync(existing, rid, import, token);
                return;
            }
        }
        string temporary = path + "." + Guid.CreateVersion7().ToString("N") + ".download";
        try
        {
            if (rid.StartsWith("win-", StringComparison.Ordinal))
                await dependencies.PrepareWindowsAsync(rid, token);
            await releases.DownloadInstallerAsync(version, asset, temporary, token, progress);
            if (import is not null)
            {
                await using FileStream stream = new(temporary, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
                await ImportAsync(stream, rid, import, token);
            }
            await File.WriteAllTextAsync(temporary + ".json", JsonSerializer.Serialize(asset), token);
            File.Move(temporary, path, overwrite: true);
            File.Move(temporary + ".json", path + ".json", overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(temporary + ".json");
        }
    }

    private async Task ImportAsync(Stream stream, string rid, Func<AgentReleaseAsset, string, Task> save, CancellationToken token)
    {
        string temporary = Path.Combine(DirectoryPath, $"{Guid.CreateVersion7():N}.payload");
        try
        {
            AgentReleaseAsset update = await BundlePayload.ExtractAsync(stream, rid, temporary, token);
            await save(update, temporary);
        }
        finally { File.Delete(temporary); }
    }

    internal async Task<AgentReleaseAsset?> MetadataAsync(string version, string rid, CancellationToken token)
    {
        string path = PathFor(version, rid);
        if (!IsCached(version, rid)) return null;
        try
        {
            AgentReleaseAsset? asset = JsonSerializer.Deserialize<AgentReleaseAsset>(await File.ReadAllTextAsync(path + ".json", token));
            return asset?.RuntimeIdentifier == rid && PackageRules.IsHash(asset.Sha256) && asset.Size > 0 ? asset : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (JsonException) { return null; }
    }

    public async Task<Stream?> OpenAsync(string version, string rid, CancellationToken token)
    {
        AgentReleaseAsset? asset = await MetadataAsync(version, rid, token);
        return asset?.RuntimeIdentifier == rid ? await OpenVerifiedAsync(version, asset, token) : null;
    }

    private async Task<Stream?> OpenVerifiedAsync(string version, AgentReleaseAsset asset, CancellationToken token)
    {
        string path = PathFor(version, asset.RuntimeIdentifier);
        if (!PackageRules.IsHash(asset.Sha256)) return null;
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
