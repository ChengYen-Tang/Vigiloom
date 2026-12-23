using Microsoft.Extensions.Configuration;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Agent.Security;
using Vigiloom.Contracts.Events;
using Vigiloom.Contracts.Network;
using Vigiloom.Contracts.Notifications;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Services;

namespace Vigiloom.Infrastructure.Messaging;

/// <summary>Shared routing so each publisher provisions subscriber queues before publication.</summary>
public static class VigiloomEventTopology
{
    public const string Network = "network";
    public const string Resources = "resources";
    public const string Agent = "agent";
    public const string Observability = "observability";
    public const string Operations = "operations";
    public const string Security = "security";

    public static EventTopology Create(IConfiguration configuration) => new(configuration["RabbitMQ:Exchange"] ?? "vigiloom.events",
    [
        new(Queue(configuration, Network), [nameof(NetworkDeviceChanged), nameof(DeviceDeleted)]),
        new(Queue(configuration, Resources), [nameof(ServiceInstanceDeleted), nameof(ApplicationHistoryDeleted), nameof(AgentNetworkReported)]),
        new(Queue(configuration, Agent), [nameof(DeviceDeleted), nameof(AgentDeviceChanged), nameof(AgentAssignmentChanged), nameof(AgentRegistrationChanged), nameof(YaraScanChanged)]),
        new(Queue(configuration, Observability), [nameof(ApplicationDeleted), nameof(ApplicationApproved), nameof(ApplicationStateChanged), nameof(ApplicationPublicationChanged)]),
        new(Queue(configuration, Security), [nameof(DeviceDeleted), nameof(YaraScanStarted), nameof(HostSecurityBatchReady), nameof(HostInventoryDelivery),
            HostLogDispatch.MessageType, HostLogDispatch.IocMessageType, HostLogDispatch.CombinedMessageType]),
        new(Queue(configuration, Operations), [nameof(DeviceDeleted), nameof(ApplicationHistoryDeleted), nameof(ServiceInstanceDeleted), PingTransitionDelivery.Kind, HealthTransitionDelivery.Kind, EventTimelineWork.Kind,
            EventTimelineWork.BatchKind, NotificationWork.Kind, OperationAuditWork.Kind, nameof(GroupAuditRecorded), nameof(AgentRegistrationAudit),
            nameof(AgentVersionAssignmentAudit), nameof(PublicTemplateAuditRecorded), nameof(PublicationSettingAudit),
            nameof(ApplicationApprovalAudit), nameof(ApplicationStateAudit)])
    ]);

    public static string Queue(IConfiguration configuration, string service) =>
        configuration[$"RabbitMQ:Queues:{service}"] ?? $"vigiloom.events.{service}";

    public static EventSubscription For(EventTopology topology, IConfiguration configuration, string service) =>
        topology.Subscriptions.Single(x => x.Queue == Queue(configuration, service));
}
