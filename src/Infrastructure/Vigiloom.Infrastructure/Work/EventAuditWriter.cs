using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Vigiloom.BuildingBlocks.Operations;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Messaging;

namespace Vigiloom.Infrastructure.Work;

/// <summary>Enqueues a structured audit event with the source service's transaction.</summary>
public sealed class EventAuditWriter(OutboxWriter outbox) : IOperationAuditWriter<OperationAudit>
{
    public Task AppendAsync(DbConnection connection, DbTransaction transaction, OperationAudit audit, CancellationToken cancellationToken)
    {
        _ = OperationAuditValidation.Encode(audit);
        if (connection is not SqlConnection sql || transaction is not SqlTransaction sqlTransaction)
            throw new InvalidOperationException("A SQL Server transaction is required.");
        return outbox.WriteAsync(EventOutbox.Wrap(Guid.CreateVersion7(), OperationAuditWork.Kind, JsonSerializer.Serialize(audit)), sql, sqlTransaction, cancellationToken);
    }
}
