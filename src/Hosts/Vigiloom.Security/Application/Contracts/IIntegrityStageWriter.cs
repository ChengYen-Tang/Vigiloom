using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Intelligence;
using System.Data.Common;

namespace Vigiloom.Security.Application.Contracts;

public interface IIntegrityStageWriter
{
    Task<IntegrityStageResult> StageAsync(DbConnection connection, DbTransaction transaction, IntegrityOwner owner,
        IntegrityChunk chunk, DateTimeOffset databaseNow, CancellationToken token);
}
