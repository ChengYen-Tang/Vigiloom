using System.Data.Common;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Observability;

internal interface IHealthTransitionSink
{
    Task RecordAsync(HealthTransition transition, DbConnection connection, DbTransaction transaction, CancellationToken token);
}
