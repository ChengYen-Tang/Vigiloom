using Vigiloom.Contracts.Agent;

namespace Vigiloom.Infrastructure.Clients.Packages;

public interface IAgentPackageQuery
{
    Task<AgentPackagePage> GetAsync(int page, CancellationToken cancellationToken);
    Task<IReadOnlyList<AgentPackageView>> GetVersionsAsync(string[] versions, CancellationToken cancellationToken);
}

public interface IAgentPackageLibrary
{
    Task<bool> CacheAsync(string version, string runtimeIdentifier, CancellationToken token);
    Task<AgentPackageRemovalResult> RemoveAsync(Guid packageId, CancellationToken token);
}
