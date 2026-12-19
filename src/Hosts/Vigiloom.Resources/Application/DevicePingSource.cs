using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Persistence;
using Vigiloom.Infrastructure.Persistence;

namespace Vigiloom.Resources.Application;

public sealed class DevicePingSource(IDbContextFactory<ResourcesDbContext> contexts)
{
    private const string CurrentDevice = """
        d.Id = request.DeviceId AND d.Version = request.Version AND d.IsEnabled = 1 AND d.IsArchived = 0 AND d.Address <> ''
        AND (d.Address = request.Target OR EXISTS
            (SELECT 1 FROM resources.DeviceTargets t WITH (HOLDLOCK) WHERE t.DeviceId = d.Id AND t.Address = request.Target))
        """;
    private const string CurrentTarget = "EXISTS (SELECT 1 FROM resources.Devices d WITH (HOLDLOCK) WHERE " + CurrentDevice + ")";

    public async Task<DeviceMonitoringContext> GetContextAsync(Guid id, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(token);
        return await GetContextAsync(id, db.Database.GetDbConnection(), transaction.GetDbTransaction(), token);
    }

    public async Task<DeviceMonitoringContext?> VerifyAsync(PingTargetVerification target, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await db.Database.OpenConnectionAsync(token);
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"""
            SELECT d.Name, g.Id, g.Name
            FROM (VALUES (@id, @version, @target)) AS request(DeviceId, Version, Target)
            INNER JOIN resources.Devices d WITH (HOLDLOCK) ON {CurrentDevice}
            LEFT JOIN resources.DeviceGroups membership ON membership.DeviceId = d.Id
            LEFT JOIN resources.Groups g ON g.Id = membership.GroupId
            ORDER BY g.Name
            """;
        AddTarget(command, target);
        await using DbDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        string name = reader.GetString(0);
        List<ResourceGroupSnapshot> groups = [];
        do
        {
            if (!reader.IsDBNull(1)) groups.Add(new(reader.GetGuid(1), reader.GetString(2)));
        }
        while (await reader.ReadAsync(token));
        return new(name, groups);
    }

    public async Task<bool> IsCurrentAsync(PingTargetVerification target, CancellationToken token)
    {
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await db.Database.OpenConnectionAsync(token);
        return await IsCurrentAsync(target, db.Database.GetDbConnection(), null, token);
    }

    /// <summary>Returns the positions of targets whose device versions and addresses are still current.</summary>
    public async Task<int[]> CurrentPositionsAsync(IReadOnlyList<PingTargetVerification> targets, CancellationToken token)
    {
        string payload = JsonSerializer.Serialize(targets.Select(target => new
        {
            target.DeviceId,
            VersionHex = Convert.ToHexString(target.Version),
            target.Target
        }));
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        await db.Database.OpenConnectionAsync(token);
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = $"""
            SELECT CONVERT(int, entry.[key])
            FROM OPENJSON(@targets) entry
            CROSS APPLY OPENJSON(entry.[value])
                WITH (DeviceId uniqueidentifier, VersionHex char(16), Target nvarchar(253)) AS target
            CROSS APPLY (VALUES (target.DeviceId, CONVERT(varbinary(8), target.VersionHex, 2), target.Target)) AS request(DeviceId, Version, Target)
            WHERE {CurrentTarget}
            """;
        Add(command, "@targets", DbType.String, payload);
        List<int> current = new(targets.Count);
        await using DbDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) current.Add(reader.GetInt32(0));
        return current.ToArray();
    }

    public async IAsyncEnumerable<PingDeviceSnapshot> ReadEnabledAsync([EnumeratorCancellation] CancellationToken token, Guid? deviceId = null)
    {
        long after = 0;
        while (true)
        {
            await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
            IQueryable<Domain.Device> enabled = EnabledDevices(db).Where(x => x.RowId > after);
            if (deviceId is { } id) enabled = enabled.Where(x => x.Id == id);
            const int pageSize = 250;
            DeviceRow[] devices = await enabled.OrderBy(x => x.RowId).Take(deviceId.HasValue ? 1 : pageSize)
                .Select(x => new DeviceRow(x.Id, x.RowId, x.Address, x.Version, x.AdapterPlanJson)).ToArrayAsync(token);
            if (devices.Length == 0) yield break;
            after = devices[^1].RowId;
            Guid[] ids = devices.Select(x => x.Id).ToArray();
            IQueryable<Domain.DeviceTarget> targetQuery = db.DeviceTargets.AsNoTracking();
            Domain.DeviceTarget[] targets = await (deviceId is { } targetDeviceId
                ? targetQuery.Where(x => x.DeviceId == targetDeviceId)
                : targetQuery.Where(x => ids.Contains(x.DeviceId))).ToArrayAsync(token);
            foreach (PingDeviceSnapshot device in BuildSnapshots(devices, targets)) yield return device;
            if (deviceId.HasValue || devices.Length < pageSize) yield break;
        }
    }

    internal static async Task<PingDeviceSnapshot[]> LoadCatalogAsync(ResourcesDbContext db, CancellationToken token)
    {
        IQueryable<Domain.Device> enabled = EnabledDevices(db);
        DeviceRow[] devices = await enabled.OrderBy(device => device.RowId)
            .Select(device => new DeviceRow(device.Id, device.RowId, device.Address, device.Version, device.AdapterPlanJson)).ToArrayAsync(token);
        Domain.DeviceTarget[] targets = await db.DeviceTargets.AsNoTracking()
            .Where(target => enabled.Any(device => device.Id == target.DeviceId)).ToArrayAsync(token);
        return BuildSnapshots(devices, targets).ToArray();
    }

    private static IQueryable<Domain.Device> EnabledDevices(ResourcesDbContext db) =>
        db.Devices.AsNoTracking().Where(device => device.IsEnabled && !device.IsArchived && device.Address != "");

    private static IEnumerable<PingDeviceSnapshot> BuildSnapshots(DeviceRow[] devices, Domain.DeviceTarget[] targets)
    {
        ILookup<Guid, string> lookup = targets.ToLookup(target => target.DeviceId, target => target.Address);
        foreach (DeviceRow device in devices)
            yield return new(device.Id, device.Version, lookup[device.Id].Prepend(device.Address).Distinct(StringComparer.Ordinal).ToArray(),
                AdapterPlan.Read(device.AdapterPlanJson)?.ByAddress);
    }

    private static async Task<bool> IsCurrentAsync(PingTargetVerification target, DbConnection connection, DbTransaction? transaction, CancellationToken token)
    {
        await using DbCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT CAST(CASE WHEN {CurrentTarget} THEN 1 ELSE 0 END AS bit)
            FROM (VALUES (@id, @version, @target)) AS request(DeviceId, Version, Target)
            """;
        AddTarget(command, target);
        return await command.ExecuteScalarAsync(token) is true;
    }

    private static void AddTarget(DbCommand command, PingTargetVerification target)
    {
        Add(command, "@id", DbType.Guid, target.DeviceId);
        Add(command, "@version", DbType.Binary, target.Version);
        Add(command, "@target", DbType.String, target.Target);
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

    private sealed record DeviceRow(Guid Id, long RowId, string Address, byte[] Version, string? AdapterPlanJson);
}
