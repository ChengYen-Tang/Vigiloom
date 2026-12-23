using System.Text.Json;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.Application;

/// <summary>Persists resource changes for delivery with the owning business transaction.</summary>
public sealed class ResourceWork(EventOutbox writer)
{
    public async Task<Guid> PublishAsync<T>(ResourcesDbContext db, T message, CancellationToken token) where T : notnull
    {
        _ = message switch
        {
            NetworkDeviceChanged or DeviceDeleted => true,
            AgentDeviceChanged or AgentAssignmentChanged or AgentRegistrationChanged => true,
            ApplicationApproved or ApplicationDeleted or ApplicationStateChanged or ApplicationPublicationChanged => true,
            GroupAuditRecorded or AgentRegistrationAudit or AgentVersionAssignmentAudit or PublicTemplateAuditRecorded or
                PublicationSettingAudit or ApplicationApprovalAudit or ApplicationStateAudit => true,
            _ => throw new ArgumentException("Unsupported resource work type.", nameof(message))
        };
        Guid id = Guid.CreateVersion7();
        await writer.WriteAsync(new(id, typeof(T).Name, JsonSerializer.Serialize(message)), db, token);
        return id;
    }
}
