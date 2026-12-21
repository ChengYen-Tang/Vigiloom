using Vigiloom.Contracts.Services;

namespace Vigiloom.Infrastructure.Clients.Management;

public enum DeploymentLinkStatus { Saved, NotFound, Conflict, Invalid }
public sealed record DeploymentLinkResult(DeploymentLinkStatus Status, Guid? Id = null);

public interface IDeploymentLinks
{
    Task<DeploymentLinkPage?> ListAsync(Guid serviceId, int page, CancellationToken token);
    Task<DeploymentLinkResult> CreateAsync(Guid serviceId, CreateDeploymentLink input, Guid actor, CancellationToken token);
    Task<DeploymentLinkStatus> EndAsync(Guid serviceId, Guid id, EndDeploymentLink input, Guid actor, CancellationToken token);
}
