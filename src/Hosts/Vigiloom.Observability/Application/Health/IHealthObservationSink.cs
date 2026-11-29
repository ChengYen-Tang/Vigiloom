using System.Data.Common;
using Vigiloom.Observability.Domain.Health;

namespace Vigiloom.Observability.Application.Health;

/// <summary>Records a committed health observation for downstream consumers.</summary>
public interface IHealthObservationSink
{
    Task RecordAsync(Guid serviceId, Guid targetId, HealthObservationKind kind, DateTimeOffset receivedAt,
        DbConnection connection, DbTransaction transaction, CancellationToken token);
}
