using System.Data.Common;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;

namespace Vigiloom.Observability.Tests.Fixtures;

internal sealed class NoopAuditWriter : IOperationAuditWriter<OperationAudit>
{
    public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken token) => Task.CompletedTask;
}
