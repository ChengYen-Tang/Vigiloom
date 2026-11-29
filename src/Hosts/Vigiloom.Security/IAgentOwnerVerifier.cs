using Vigiloom.Contracts.Agent.Inventory;

namespace Vigiloom.Security;

/// <summary>Checks the current Agent ownership through Resources.</summary>
public interface IAgentOwnerVerifier
{
    Task<bool> IsCurrentAsync(InventoryOwner owner, CancellationToken token);
}
