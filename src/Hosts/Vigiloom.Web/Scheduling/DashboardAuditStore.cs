using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Infrastructure.Scheduling.Persistence;

namespace Vigiloom.Web.Scheduling;

/// <summary>Records dashboard mutations in the shared scheduling database.</summary>
internal sealed class DashboardAuditStore(IDbContextFactory<SchedulingDbContext> contexts)
{
    public async Task<long[]> BeginAsync(Guid actor, string action, IReadOnlyList<string> jobIds, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = "INSERT INTO [scheduling].[DashboardAudit] ([ActorId], [OccurredAt], [Action], [JobId], [Result]) OUTPUT INSERTED.[RowId] VALUES (@actor, @time, @action, @job, @result)";
        Add(command, "@actor", actor);
        Add(command, "@time", DateTimeOffset.UtcNow);
        Add(command, "@action", action);
        var job = Add(command, "@job", DBNull.Value);
        Add(command, "@result", "started");
        var ids = new long[jobIds.Count];
        for (var i = 0; i < jobIds.Count; i++)
        {
            job.Value = jobIds[i];
            ids[i] = Convert.ToInt64(await command.ExecuteScalarAsync(token));
        }
        await transaction.CommitAsync(token);
        return ids;
    }

    public async Task CompleteAsync(long[] ids, string result, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        foreach (var id in ids)
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [scheduling].[DashboardAudit] SET [Result] = {result} WHERE [RowId] = {id}", token);
        await transaction.CommitAsync(token);
    }

    private static DbParameter Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
        return parameter;
    }
}
