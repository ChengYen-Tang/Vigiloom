using Vigiloom.Contracts.Operations;

namespace Vigiloom.Observability.Application.Telemetry;

/// <summary>Delivers one authorized OTLP Log request to the central Log owner.</summary>
public interface IApplicationLogDelivery
{
    Task<LogReceipt> ReserveAsync(ApplicationLogReservation request, CancellationToken token) =>
        throw new NotSupportedException("Diagnostic log admission requires the Operations service.");
    Task<LogReceipt> SendSourcesAsync(ApplicationLogBatch[] batches, CancellationToken token);
    Task<LogReceipt> SendAsync(ApplicationLogBatch batch, CancellationToken token);
}
