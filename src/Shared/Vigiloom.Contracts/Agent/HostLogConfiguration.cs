namespace Vigiloom.Contracts.Agent;

public enum HostLogConfigurationStatus { Success, NotFound, Conflict, LimitReached }

public sealed record HostLogConfigurationResult(HostLogConfigurationStatus Status, HostLogSourceView? Source = null);

public interface IHostLogConfiguration
{
    Task<IReadOnlyList<HostLogSourceView>?> ListAsync(Guid deviceId, CancellationToken token);
    Task<HostLogConfigurationResult> CreateAsync(Guid deviceId, HostLogSourceCreate input, Guid actor, CancellationToken token);
    Task<HostLogConfigurationResult> UpdateAsync(Guid deviceId, Guid sourceId, HostLogSourceUpdate input, Guid actor, CancellationToken token);
    Task<HostLogConfigurationResult> RetireAsync(Guid deviceId, Guid sourceId, string versionText, Guid actor, CancellationToken token);
}

public sealed record HostLogSourceCreateCommand(HostLogSourceCreate Input, Guid Actor);
public sealed record HostLogSourceUpdateCommand(HostLogSourceUpdate Input, Guid Actor);
public sealed record HostLogSourceRetireCommand(string Version, Guid Actor);
