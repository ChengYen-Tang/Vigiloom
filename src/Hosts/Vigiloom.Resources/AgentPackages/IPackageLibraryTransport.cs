using Vigiloom.Contracts.Agent;
namespace Vigiloom.Resources.AgentPackages;

public interface IPackageLibraryTransport
{
    bool IsCached(string archiveHash, string manifestHash);
    Task SaveAsync(AgentReleaseAsset asset, string manifestHash, byte[] manifest, Func<string, Task> writeArchive, CancellationToken token);
    Task<byte[]?> ReadManifestAsync(string hash, CancellationToken token);
    Task<Stream?> OpenCachedAsync(string hash, long size, CancellationToken token);
    Task RemoveCachedAsync(string archiveHash, string manifestHash, IReadOnlyList<string> otherManifests, CancellationToken token);
}
