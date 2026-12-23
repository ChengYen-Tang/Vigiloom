using Vigiloom.Contracts.Agent;

namespace Vigiloom.Resources.Application.AgentPackages;

public interface IHostAgentVersion
{
    Task<FleetObservations> ReadFleetAsync(FleetLookup lookup, CancellationToken token);
    Task<AgentVersionObservation?> GetAsync(Guid agentId, CancellationToken token);
}
