using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Resources;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

public sealed class ApplicationDiscoveryBusyException() : InvalidOperationException("Could not acquire the candidate lock.");

/// <summary>Records service identity only after the telemetry receiver authenticates its source.</summary>
public sealed class ApplicationDiscovery(IDbContextFactory<ResourcesDbContext> contexts)
{
    public async Task<ApplicationObservationStatus> ObserveAsync(ApplicationObservation observation, CancellationToken token)
    {
        ApplicationCandidate proposed = new(observation.SourceId, observation.ServiceKey, observation.Environment,
            observation.DisplayName, observation.ServiceNamespace, DateTimeOffset.UnixEpoch);
        byte[] namespaceBytes = Encoding.Unicode.GetBytes(proposed.ServiceNamespace);
        await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
        return await db.ApplicationServices.AsNoTracking().AnyAsync(s => s.SourceId == proposed.SourceId &&
            s.ServiceNamespaceBytes == namespaceBytes && s.ServiceKey == proposed.ServiceKey && s.Environment == proposed.Environment, token)
            ? ApplicationObservationStatus.AlreadyApproved : ApplicationObservationStatus.Recorded;
    }

    internal static Task<DateTimeOffset> DatabaseTimeAsync(ResourcesDbContext db, CancellationToken token) =>
        db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);

    internal static async Task LockAsync(ResourcesDbContext db, IDbContextTransaction transaction, CancellationToken token)
    {
        await using System.Data.Common.DbCommand command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = transaction.GetDbTransaction();
        command.CommandText = "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = N'Vigiloom.ResourceCandidates', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000; SELECT @r";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(token)) < 0) throw new ApplicationDiscoveryBusyException();
    }
}
