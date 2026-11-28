using System.Data.Common;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Observability;

public interface IHealthTransitionSink
{
    Task RecordAsync(HealthTransition transition, DbConnection connection, DbTransaction transaction, CancellationToken token);
}
