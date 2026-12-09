using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Persistence;
using Vigiloom.Infrastructure.Persistence;

namespace Vigiloom.Resources.Application;

public sealed class DevicePingSource(IDbContextFactory<ResourcesDbContext> contexts)
{
    public async Task<DeviceMonitoringContext> GetContextAsync(Guid id, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        return await GetContextAsync(id, db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
    }

    public async Task<DeviceMonitoringContext?> VerifyAsync(PingTargetVerification target, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        DbConnection connection = db.Database.GetDbConnection();
        bool current = await IsCurrentAsync(target, connection, transaction.GetDbTransaction(), token);
        if (!current) return null;
        return await GetContextAsync(target.DeviceId, connection, transaction.GetDbTransaction(), token);
    }

    public async Task<bool> IsCurrentAsync(PingTargetVerification target, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await db.Database.OpenConnectionAsync(token);
        return await IsCurrentAsync(target, db.Database.GetDbConnection(), null, token);
    }

    public async IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync([EnumeratorCancellation] CancellationToken token, Guid? deviceId = null)
    {
        long after = 0;
        while (true)
        {
            await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
            IQueryable<Domain.Device> enabled = db.Devices.AsNoTracking().Where(x => x.RowId > after && x.IsEnabled && !x.IsArchived);
            if (deviceId is { } id) enabled = enabled.Where(x => x.Id == id);
            const int pageSize = 250;
            DeviceRow[] devices = await enabled.OrderBy(x => x.RowId).Take(deviceId.HasValue ? 1 : pageSize)
                .Select(x => new DeviceRow(x.Id, x.RowId, x.Address, x.Version)).ToArrayAsync(token);
            if (devices.Length == 0) yield break;
            after = devices[^1].RowId;
            Guid[] ids = devices.Select(x => x.Id).ToArray();
            IQueryable<Domain.DeviceTarget> targetQuery = db.DeviceTargets.AsNoTracking();
            Domain.DeviceTarget[] targets = await (deviceId is { } targetDeviceId
                ? targetQuery.Where(x => x.DeviceId == targetDeviceId)
                : targetQuery.Where(x => ids.Contains(x.DeviceId))).ToArrayAsync(token);
            ILookup<Guid, string> lookup = targets.ToLookup(x => x.DeviceId, x => x.Address);
            foreach (DeviceRow device in devices)
                yield return new(device.Id, device.Version, lookup[device.Id].Prepend(device.Address).Distinct(StringComparer.Ordinal).ToArray());
            if (deviceId.HasValue || devices.Length < pageSize) yield break;
        }
    }

    private static async Task<bool> IsCurrentAsync(PingTargetVerification target, DbConnection connection, DbTransaction? transaction, CancellationToken token)
    {
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM resources.Devices d WITH (HOLDLOCK)
                WHERE d.Id = @id AND d.Version = @version AND d.IsEnabled = 1 AND d.IsArchived = 0
                  AND (d.Address = @target OR EXISTS
                       (SELECT 1 FROM resources.DeviceTargets t WITH (HOLDLOCK) WHERE t.DeviceId = d.Id AND t.Address = @target))
            ) THEN 1 ELSE 0 END AS bit)
            """;
        Add(command, "@id", DbType.Guid, target.DeviceId);
        Add(command, "@version", DbType.Binary, target.Version);
        Add(command, "@target", DbType.String, target.Target);
        return await command.ExecuteScalarAsync(token) is true;
    }

    public async Task<DeviceMonitoringContext> GetContextAsync(Guid id, DbConnection connection, DbTransaction transaction, CancellationToken token)
    {
        DbContextOptions<ResourcesDbContext> options = new DbContextOptionsBuilder<ResourcesDbContext>()
            .UseSqlServer(connection, sql => sql.UseCompatibilityLevel(SqlServerRegistration.CompatibilityLevel)
                .MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
        await using ResourcesDbContext db = new(options);
        await db.Database.UseTransactionAsync(transaction, token);
        string name = await db.Devices.AsNoTracking().Where(x => x.Id == id).Select(x => x.Name).SingleAsync(token);
        ResourceGroupSnapshot[] groups = await (from member in db.DeviceGroups.AsNoTracking()
                            join item in db.Groups.AsNoTracking() on member.GroupId equals item.Id
                            where member.DeviceId == id
                            orderby item.Name
                            select new ResourceGroupSnapshot(item.Id, item.Name)).ToArrayAsync(token);
        return new(name, groups);
    }

    private static void Add(DbCommand command, string name, DbType type, object value)
    {
        DbParameter? parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.DbType = type; parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private sealed record DeviceRow(Guid Id, long RowId, string Address, byte[] Version);
}
