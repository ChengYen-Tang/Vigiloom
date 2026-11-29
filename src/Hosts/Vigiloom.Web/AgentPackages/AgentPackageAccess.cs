using Vigiloom.Contracts.Agent;

namespace Vigiloom.Web.AgentPackages;

internal interface IAgentPackageQuery
{
    Task<AgentPackagePage> GetAsync(int page, CancellationToken cancellationToken);
    Task<IReadOnlyList<AgentPackageView>> GetVersionsAsync(string[] versions, CancellationToken cancellationToken);
}

internal interface IAgentPackageLibrary
{
    Task<bool> CacheAsync(string version, string runtimeIdentifier, CancellationToken token);
    Task<AgentPackageRemovalResult> RemoveAsync(Guid packageId, CancellationToken token);
}
