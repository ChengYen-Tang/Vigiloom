using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.DeploymentLinks;

public sealed class InstanceDeploymentCleanup(IDbContextFactory<ResourceDeploymentLinksDbContext> contexts) : IServiceEventHandler
{
    public async Task HandleAsync(ServiceEvent message, CancellationToken cancellationToken)
    {
        if (message.Kind != nameof(ServiceInstanceDeleted) ||
            JsonSerializer.Deserialize<ServiceInstanceDeleted>(message.Payload) is not ServiceInstanceDeleted deleted ||
            deleted.ServiceId.Version != 7 || deleted.InstanceId.Version != 7)
            throw new InvalidOperationException("Expected a service instance deletion.");

        await using ResourceDeploymentLinksDbContext db = await contexts.CreateDbContextAsync(cancellationToken);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // A concurrent link creation holds the same service lock while verifying the instance.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DECLARE @service uniqueidentifier;
            SELECT @service = Id FROM resources.ApplicationServices WITH (UPDLOCK,HOLDLOCK) WHERE Id = {deleted.ServiceId};
            DELETE FROM resources.DeploymentLinks WHERE ServiceInstanceId = {deleted.InstanceId};
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
