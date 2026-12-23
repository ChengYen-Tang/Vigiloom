using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Vigiloom.Contracts.Services;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.DeploymentLinks;

public sealed class InstanceDeploymentCleanup(IDbContextFactory<ResourceDeploymentLinksDbContext> contexts) : IServiceEventHandler
{
    public async Task HandleAsync(ServiceEvent message, CancellationToken cancellationToken)
    {
        if (message.Kind == nameof(ApplicationHistoryDeleted))
        {
            ApplicationHistoryDeleted application = JsonSerializer.Deserialize<ApplicationHistoryDeleted>(message.Payload)
                ?? throw new InvalidOperationException("Missing application deletion.");
            if (application.InstanceIds.Length == 0) return;
            await using ResourceDeploymentLinksDbContext links = await contexts.CreateDbContextAsync(cancellationToken);
            await links.Links.Where(x => application.InstanceIds.Contains(x.ServiceInstanceId)).ExecuteDeleteAsync(cancellationToken);
            return;
        }
        if (message.Kind != nameof(ServiceInstanceDeleted) ||
            JsonSerializer.Deserialize<ServiceInstanceDeleted>(message.Payload) is not ServiceInstanceDeleted deleted ||
            deleted.ServiceId.Version != 7 || deleted.InstanceId.Version != 7)
            throw new InvalidOperationException("Expected a service instance deletion.");

        await using ResourceDeploymentLinksDbContext db = await contexts.CreateDbContextAsync(cancellationToken);
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // A concurrent link creation holds the same service lock while verifying the instance.
        await db.Database.ExecuteSqlAsync($"""
            DECLARE @service uniqueidentifier;
            SELECT @service = Id FROM resources.ApplicationServices WITH (UPDLOCK,HOLDLOCK) WHERE Id = {deleted.ServiceId};
            DELETE FROM resources.DeploymentLinks WHERE ServiceInstanceId = {deleted.InstanceId};
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
