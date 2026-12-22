extern alias ResourcesHost;

using ResourcesHost::Vigiloom.Resources.AgentPackages;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Tests.Fixtures;

internal sealed class AvailablePackageTransport : IPackageLibraryTransport
{
    public bool IsCached(string archiveHash, string manifestHash) => true;
    public Task SaveAsync(string version, AgentReleaseAsset asset, string manifestHash, byte[] manifest, GitHubAgentReleases github, CancellationToken token, Func<bool, int, Task>? progress = null) => throw new NotSupportedException();
    public Task<byte[]?> ReadManifestAsync(string hash, CancellationToken token) => throw new NotSupportedException();
    public Task<Stream?> OpenCachedAsync(string hash, long size, CancellationToken token) => throw new NotSupportedException();
    public Task RemoveCachedAsync(string archiveHash, string manifestHash, IReadOnlyList<string> otherManifests, CancellationToken token) => throw new NotSupportedException();
}
