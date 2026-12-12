using System.Data;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Operations.Persistence;

namespace Vigiloom.Operations.Application.Line;

public sealed record LineDeliveryView(Guid Id, string Status, string? FailureCode, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);
public sealed record LineDeliverySummary(Guid Id, string GroupName, string Status, string? FailureCode, DateTimeOffset CreatedAt, bool IsTest,
    DateTimeOffset? FirstAttemptAt, DateTimeOffset? CompletedAt, string? Message);

public sealed class LineDeliveryStatus(IDbContextFactory<OperationsDbContext> contexts)
{
    public async Task<IReadOnlyList<LineDeliverySummary>> GetRecentAsync(CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        await db.Database.OpenConnectionAsync(token);
        await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = """
            SELECT TOP (20) d.Id, g.Name, d.CreatedAt, d.CompletedAt, d.FailureCode, o.State, o.LastFailureCode,
                   CAST(CASE WHEN d.NotificationId IS NULL THEN 1 ELSE 0 END AS bit), d.FirstAttemptAt,
                   CASE WHEN d.RemainingNotificationIds IS NULL THEN d.Text END
            FROM operations.LineDeliveries d
            LEFT JOIN operations.LineGroups g ON g.Id = d.GroupId
            LEFT JOIN scheduling.Outbox o ON o.MessageId = d.Id
            ORDER BY d.RowId DESC
            """;
        await using System.Data.Common.DbDataReader reader = await command.ExecuteReaderAsync(token);
        List<LineDeliverySummary> result = new();
        while (await reader.ReadAsync(token))
        {
            bool completed = !reader.IsDBNull(3);
            string? failure = reader.IsDBNull(4) ? null : reader.GetString(4);
            int state = reader.IsDBNull(5) ? -1 : Convert.ToInt32(reader.GetValue(5));
            string? outboxFailure = reader.IsDBNull(6) ? null : reader.GetString(6);
            string status = completed ? failure is null ? "accepted" : "failed" : state == 3 ? "failed" : state == -1 ? "unknown" : "pending";
            result.Add(new(reader.GetGuid(0), reader.IsDBNull(1) ? "未命名群組" : reader.GetString(1), status,
                failure ?? (state == 3 ? outboxFailure : null), reader.GetFieldValue<DateTimeOffset>(2), reader.GetBoolean(7),
                reader.IsDBNull(8) ? null : reader.GetFieldValue<DateTimeOffset>(8),
                completed ? reader.GetFieldValue<DateTimeOffset>(3) : null, reader.IsDBNull(9) ? null : reader.GetString(9)));
        }
        return result;
    }

    public async Task<LineDeliveryView?> GetAsync(Guid id, CancellationToken token)
    {
        await using OperationsDbContext db = await contexts.CreateDbContextAsync(token);
        Domain.LineDelivery? delivery = await db.LineDeliveries.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token);
        if (delivery is null) return null;
        if (delivery.CompletedAt is not null)
            return new(id, delivery.FailureCode is null ? "accepted" : "failed", delivery.FailureCode, delivery.CreatedAt, delivery.CompletedAt);

        await db.Database.OpenConnectionAsync(token);
        await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT State, LastFailureCode FROM scheduling.Outbox WHERE MessageId = @id";
        System.Data.Common.DbParameter? parameter = command.CreateParameter();
        parameter.ParameterName = "@id";
        parameter.DbType = DbType.Guid;
        parameter.Value = id;
        command.Parameters.Add(parameter);
        await using System.Data.Common.DbDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return new(id, "unknown", null, delivery.CreatedAt, null);
        int state = Convert.ToInt32(reader.GetValue(0));
        string? failure = reader.IsDBNull(1) ? null : reader.GetString(1);
        return new(id, state == 3 ? "failed" : "pending", failure, delivery.CreatedAt, null);
    }
}
