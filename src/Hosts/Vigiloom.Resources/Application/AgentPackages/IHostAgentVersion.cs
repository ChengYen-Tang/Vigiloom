using Vigiloom.Contracts.Agent;

namespace Vigiloom.Resources.Application.AgentPackages;

public interface IHostAgentVersion
{
    Task<AgentVersionObservation?> GetAsync(Guid agentId, CancellationToken token);
}
