using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.HostMonitoring.Persistence;

namespace Vigiloom.HostMonitoring.Application;

/// <summary>Serializes Agent operations for one device within the caller's transaction.</summary>
internal static class AgentDeviceLock
{
    private const string AcquireSql = """
        DECLARE @result int;
        EXEC @result = sys.sp_getapplock @Resource = @name, @LockMode = 'Exclusive',
             @LockOwner = 'Transaction', @LockTimeout = 5000;
        """;

    private const string CheckDeviceSql = """

        IF @result < 0
            SELECT @result;
        ELSE IF EXISTS (SELECT 1 FROM [agent].[DeletedHostDevices] WITH (HOLDLOCK) WHERE [DeviceId] = @device)
            SELECT 0;
        ELSE
            SELECT 1;
        """;

    private static async Task<int> AcquireAsync(DbContext db, string resource, Guid? deviceId, CancellationToken token)
    {
        await using DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = deviceId.HasValue ? AcquireSql + CheckDeviceSql : AcquireSql + " SELECT @result;";
        AddParameter(command, "@name", DbType.String, resource);
        if (deviceId is Guid id) AddParameter(command, "@device", DbType.Guid, id);
        int result = Convert.ToInt32(await command.ExecuteScalarAsync(token));
        if (result < -1) throw new InvalidOperationException($"Agent device lock failed with status {result}.");
        return result;
    }

    private static void AddParameter(DbCommand command, string name, DbType type, object value)
    {
        DbParameter parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    public static async Task AcquireAsync(DbContext db, Guid deviceId, CancellationToken token)
    {
        if (await AcquireAsync(db, $"vigiloom.agent.device.{deviceId:D}", null, token) == -1)
            throw new InvalidOperationException("Agent device lock could not be acquired.");
    }

    public static async Task AcquireReceiptAsync(HostMonitoringDbContext db, Guid agentId, CancellationToken token) =>
        _ = await LockReceiptAsync(db, agentId, null, token);

    // Check for deletion after acquiring the same receipt lock. Hold the tombstone key range until commit.
    public static Task<bool> AcquireReceiptForDeviceAsync(HostMonitoringDbContext db, Guid agentId, Guid deviceId, CancellationToken token) =>
        LockReceiptAsync(db, agentId, deviceId, token);

    private static async Task<bool> LockReceiptAsync(HostMonitoringDbContext db, Guid agentId, Guid? deviceId, CancellationToken token)
    {
        int result = await AcquireAsync(db, $"vigiloom.agent.receipt.{agentId:D}", deviceId, token);
        if (result == -1)
            throw new InvalidOperationException("Agent receipt lock could not be acquired.");
        return !deviceId.HasValue || result == 1;
    }
}
