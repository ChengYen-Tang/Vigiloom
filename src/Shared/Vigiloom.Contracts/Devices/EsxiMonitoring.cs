using Vigiloom.Contracts.Agent;

namespace Vigiloom.Contracts.Devices;

public enum EsxiStatus
{
    Pending, Connected, Partial, InvalidCredentials, AccessDenied, NotStandalone, InvalidResponse, Unavailable,
    CertificateError, Timeout, CredentialError
}

public sealed record EsxiLog(string Source, string[] Lines);
public sealed record EsxiDiagnostics(EsxiStatus Status, EsxiLog[] Logs);
public sealed record EsxiOverview(EsxiStatus Status, DateTimeOffset? CheckedAt, DateTimeOffset? ObservedAt,
    EsxiInventory? Inventory, DateTimeOffset? MachinesAt, VirtualMachine[]? Machines, EsxiDiagnostics? Diagnostics)
{
    public bool Stale(DateTimeOffset now) => Status is not (EsxiStatus.Connected or EsxiStatus.Partial) ||
        ObservedAt is null || now - ObservedAt > TimeSpan.FromMinutes(3);
}

public interface IEsxiMonitoring
{
    Task<EsxiStatus> TestAsync(string address, EsxiLogin login, CancellationToken token);
    Task<EsxiOverview?> ReadAsync(Guid deviceId, bool includeMachines, bool includeLogs, CancellationToken token);
    Task<EsxiSample[]> PerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token);
}
