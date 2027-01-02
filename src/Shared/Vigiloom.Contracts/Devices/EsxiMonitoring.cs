using Vigiloom.Contracts.Agent;

namespace Vigiloom.Contracts.Devices;

public enum EsxiStatus
{
    Pending, Connected, Partial, InvalidCredentials, AccessDenied, NotStandalone, InvalidResponse, Unavailable,
    CertificateError, Timeout, CredentialError
}

public sealed record EsxiLog(string Source, string[] Lines);
public sealed record EsxiDiagnostics(EsxiStatus Status, EsxiLog[] Logs);
public sealed record EsxiProcess(long WorldId, string Name, long? CartelId, double? CpuPercent = null);
public sealed record EsxiListener(string Protocol, string Address, int Port, long? WorldId, string? WorldName);
public sealed record EsxiRuntime(DateTimeOffset ObservedAt, EsxiStatus ProcessStatus, EsxiProcess[] Processes,
    EsxiStatus ListenerStatus, EsxiListener[] Listeners)
{
    public EsxiStatus? CpuStatus { get; init; }
}
public sealed record EsxiOverview(EsxiStatus Status, DateTimeOffset? CheckedAt, DateTimeOffset? ObservedAt,
    EsxiInventory? Inventory, DateTimeOffset? MachinesAt, VirtualMachine[]? Machines, EsxiDiagnostics? Diagnostics)
{
    public EsxiRuntime? Runtime { get; init; }

    public bool Stale(DateTimeOffset now) => Status is not (EsxiStatus.Connected or EsxiStatus.Partial) ||
        ObservedAt is null || now - ObservedAt > TimeSpan.FromMinutes(3);
}

public interface IEsxiMonitoring
{
    Task<EsxiStatus> TestAsync(string address, EsxiLogin login, CancellationToken token);
    Task<EsxiOverview?> ReadAsync(Guid deviceId, bool includeMachines, bool includeLogs, CancellationToken token, bool includeRuntime = false);
    Task<EsxiSample[]> PerformanceAsync(Guid deviceId, DateTimeOffset from, DateTimeOffset until, CancellationToken token);
}
