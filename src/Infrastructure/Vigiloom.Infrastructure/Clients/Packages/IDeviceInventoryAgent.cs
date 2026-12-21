namespace Vigiloom.Infrastructure.Clients.Packages;

public interface IDeviceInventoryAgent
{
    Task<(bool Exists, Guid? AgentId)> ResolveAsync(Guid deviceId, CancellationToken token);
}
