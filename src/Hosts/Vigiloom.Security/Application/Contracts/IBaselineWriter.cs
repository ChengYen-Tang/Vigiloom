using Vigiloom.Contracts.Agent.Inventory;
using Vigiloom.Contracts.Agent.Integrity;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Intelligence;
using System.Data.Common;

namespace Vigiloom.Security.Application.Contracts;

/// <summary>Stores observations in the authenticated batch receipt transaction.</summary>
public interface IBaselineWriter
{
    Task<bool> WriteAsync(DbConnection connection, DbTransaction transaction, Guid agentId, Guid deviceId,
        long deviceGeneration, BaselineBatch batch, DateTimeOffset receivedAt, CancellationToken cancellationToken);
}
