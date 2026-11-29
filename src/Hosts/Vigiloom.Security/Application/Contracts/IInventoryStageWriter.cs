using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Intelligence;
using System.Data.Common;

namespace Vigiloom.Security.Application.Contracts;

public interface IInventoryStageWriter
{
    Task<InventoryStageResult> StageAsync(DbConnection connection, DbTransaction transaction, InventoryOwner owner,
        InventoryChunk chunk, DateTimeOffset databaseNow, CancellationToken cancellationToken);
}
