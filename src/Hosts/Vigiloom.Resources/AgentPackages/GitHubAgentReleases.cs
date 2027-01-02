using Vigiloom.Contracts.Agent;
using System.Buffers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text;
using Vigiloom.UpdateSecurity;

namespace Vigiloom.Resources.AgentPackages;

/// <summary>Reads Agent releases and their asset hashes from the public Vigiloom repository.</summary>
public sealed class GitHubAgentReleases(HttpClient client)
{
    private const string Repository = "repos/ChengYen-Tang/Vigiloom";
    private const int PageSize = 100;

    public async Task<AgentReleasePage> GetAsync(int page, CancellationToken cancellationToken)
    {
        if (page < 1) throw new ArgumentOutOfRangeException(nameof(page));
        Release[] releases = await client.GetFromJsonAsync<Release[]>(
            $"{Repository}/releases?per_page={PageSize}&page={page}", cancellationToken) ?? [];
        AgentRelease[] items = releases.Select(ToAgentRelease).OfType<AgentRelease>().ToArray();
        return new(items, page, releases.Length == PageSize);
    }

    public async Task<AgentReleaseAsset?> GetAssetAsync(string version, string runtimeIdentifier, CancellationToken cancellationToken)
    {
        if (!PackageRules.TryVersion(version, out _) || !PackageRules.IsRuntime(runtimeIdentifier)) return null;
        Release? release = await client.GetFromJsonAsync<Release>(
            $"{Repository}/releases/tags/{Uri.EscapeDataString("agent-v" + version)}", cancellationToken);
        AgentReleaseAsset? asset = ToAgentRelease(release)?.Assets.FirstOrDefault(item => item.RuntimeIdentifier == runtimeIdentifier);
        return asset is { IsInstaller: true } ? await CheckInstallerAsync(version, asset, cancellationToken) : asset;
    }

    public async Task DownloadAsync(string version, AgentReleaseAsset asset, string destination, CancellationToken cancellationToken, Func<bool, int, Task>? progress = null)
        => await DownloadFileAsync(version, asset, $"agent-{asset.RuntimeIdentifier}.zip", destination, cancellationToken, progress);

    public async Task<AgentReleaseAsset?> GetInstallerAssetAsync(string version, string runtimeIdentifier, CancellationToken cancellationToken)
    {
        if (!PackageRules.TryVersion(version, out _) || !PackageRules.IsRuntime(runtimeIdentifier)) return null;
        Release? release = await client.GetFromJsonAsync<Release>(
            $"{Repository}/releases/tags/{Uri.EscapeDataString("agent-v" + version)}", cancellationToken);
        if (release is null || release.Draft) return null;
        Asset? asset = release.Assets?.FirstOrDefault(item => item.Name == InstallerName(runtimeIdentifier));
        if (asset is null || ToAgentAsset(asset) is not { } installerAsset) return null;
        return await CheckInstallerAsync(version, installerAsset, cancellationToken);
    }

    private async Task<AgentReleaseAsset?> CheckInstallerAsync(string version, AgentReleaseAsset installerAsset, CancellationToken cancellationToken)
    {
        string script = installerAsset.RuntimeIdentifier.StartsWith("win-", StringComparison.Ordinal) ? "windows/install.ps1" : "linux/install.sh";
        ReleaseSource? source = await client.GetFromJsonAsync<ReleaseSource>(
            $"{Repository}/contents/packaging/agent/{script}?ref={Uri.EscapeDataString("agent-v" + version)}", cancellationToken);
        if (source?.Content is null || source.Encoding != "base64") return null;
        try
        {
            string installer = Encoding.UTF8.GetString(Convert.FromBase64String(source.Content));
            if (!installer.Contains("install-register", StringComparison.Ordinal) &&
                !(installer.Contains("install-prepare", StringComparison.Ordinal) && installer.Contains("install-complete", StringComparison.Ordinal)))
                return null;
        }
        catch (FormatException) { return null; }
        return installerAsset;
    }

    public Task DownloadInstallerAsync(string version, AgentReleaseAsset asset, string destination, CancellationToken token, Func<bool, int, Task>? progress = null) =>
        DownloadFileAsync(version, asset, InstallerName(asset.RuntimeIdentifier), destination, token, progress);

    public static string InstallerName(string runtimeIdentifier)
    {
        if (!AgentPlatform.IsValid(runtimeIdentifier)) throw new ArgumentException("Unsupported Agent platform.", nameof(runtimeIdentifier));
        string extension = runtimeIdentifier.StartsWith("win-", StringComparison.Ordinal) ? "zip" : "tar.gz";
        return $"vigiloom-agent-{runtimeIdentifier}.{extension}";
    }

    private async Task DownloadFileAsync(string version, AgentReleaseAsset asset, string name, string destination, CancellationToken cancellationToken, Func<bool, int, Task>? progress = null)
    {
        string tag = Uri.EscapeDataString("agent-v" + version);
        string url = $"https://github.com/ChengYen-Tang/Vigiloom/releases/download/{tag}/{name}";
        using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using FileStream output = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long length = 0;
            int reported = -1;
            bool installer = name == InstallerName(asset.RuntimeIdentifier);
            while (true)
            {
                int count = await source.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (count == 0) break;
                length += count;
                if (length > asset.Size) throw new InvalidDataException("Downloaded package exceeds its GitHub size.");
                hash.AppendData(buffer, 0, count);
                await output.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                if (progress is not null)
                {
                    int percent = (int)(100d * length / asset.Size);
                    if (percent != reported) await progress(installer, reported = percent);
                }
            }
            if (length != asset.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(asset.Sha256)))
                throw new InvalidDataException("Downloaded package does not match GitHub's SHA-256.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static AgentRelease? ToAgentRelease(Release? release)
    {
        if (release is null || release.Draft || release.TagName is not { Length: > 7 } tag ||
            !tag.StartsWith("agent-v", StringComparison.Ordinal) || !PackageRules.TryVersion(tag[7..], out _)) return null;
        // A legacy release contains both files. Its standalone ZIP is authoritative.
        Asset[] files = release.Assets ?? [];
        AgentReleaseAsset[] assets = files.Select(ToAgentAsset).OfType<AgentReleaseAsset>()
            .OrderBy(asset => asset.IsInstaller).DistinctBy(asset => asset.RuntimeIdentifier).ToArray();
        return new(tag[7..], release.Prerelease, release.PublishedAt, assets);
    }

    private static AgentReleaseAsset? ToAgentAsset(Asset asset)
    {
        if (asset.Name is not { } name) return null;
        bool installer = name.StartsWith("vigiloom-agent-", StringComparison.Ordinal);
        string prefix = installer ? "vigiloom-agent-" : "agent-";
        string extension = installer && name.EndsWith(".tar.gz", StringComparison.Ordinal) ? ".tar.gz" : ".zip";
        if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(extension, StringComparison.Ordinal) ||
            name.Length <= prefix.Length + extension.Length) return null;
        string rid = name[prefix.Length..^extension.Length];
        if (!AgentPlatform.IsValid(rid) || (installer && name != InstallerName(rid))) return null;
        string? digest = asset.Digest is { } value && value.StartsWith("sha256:", StringComparison.Ordinal) ? value[7..] : null;
        return asset.Size > 0 && PackageRules.IsHash(digest)
            ? new AgentReleaseAsset(rid, asset.Size, digest!) { IsInstaller = installer } : null;
    }

    private sealed record Release(
        [property: JsonPropertyName("tag_name")] string? TagName,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("published_at")] DateTimeOffset? PublishedAt,
        [property: JsonPropertyName("assets")] Asset[]? Assets);
    private sealed record Asset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("digest")] string? Digest);
    private sealed record ReleaseSource(
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("encoding")] string? Encoding);
}

