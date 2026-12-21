using Microsoft.EntityFrameworkCore;
using Vigiloom.Contracts.Resources;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Domain;
using Vigiloom.Observability.Persistence;
using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using Vigiloom.Contracts.Services;
using System.Security.Cryptography;
using Vigiloom.Infrastructure.Work;

namespace Vigiloom.Observability;

/// <summary>Applies resource-service changes to the transitional observation database.</summary>
public sealed class ApplicationEventHandler(IDbContextFactory<ServiceObservabilityDbContext> contexts,
    IHttpClientFactory clients, ApplicationStateProjection projection) : IServiceWorkHandler
{
    public async Task<string?> ExecuteAsync(ServiceWork work, CancellationToken cancellationToken)
    {
        HttpClient resources = clients.CreateClient("resources");
        switch (work.Kind)
        {
            case nameof(ApplicationApproved):
                await Handle(JsonSerializer.Deserialize<ApplicationApproved>(work.Payload) ?? throw new InvalidOperationException("Missing application work."), contexts, resources, projection, cancellationToken);
                break;
            case nameof(ApplicationStateChanged):
                await Handle(JsonSerializer.Deserialize<ApplicationStateChanged>(work.Payload) ?? throw new InvalidOperationException("Missing application work."), resources, projection, cancellationToken);
                break;
            case nameof(ApplicationPublicationChanged):
                if (!Guid.TryParse(work.DeliveryId, out Guid deliveryId) || deliveryId.Version != 7)
                    throw new ArgumentException("A work delivery ID is required.");
                await projection.InvalidatePublicationAsync(
                    (JsonSerializer.Deserialize<ApplicationPublicationChanged>(work.Payload) ?? throw new InvalidOperationException("Missing application work.")).ServiceId,
                    cancellationToken, deliveryId, SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { work.Kind, work.Payload })));
                break;
            default: throw new InvalidOperationException("Unsupported application work type.");
        }
        return null;
    }

    public static async Task Handle(ApplicationApproved message, IDbContextFactory<ServiceObservabilityDbContext> contexts,
        HttpClient resources, ApplicationStateProjection projection, CancellationToken token)
    {
        await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        ServiceSource? source = await db.Sources.FromSql($"SELECT * FROM [service].[Sources] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {message.SourceId}")
            .SingleOrDefaultAsync(token);
        if (source is null)
        {
            if (!message.CreateSource) throw new InvalidOperationException("Application source is not yet available.");
            db.Sources.Add(ServiceSource.FromRegistration(message.SourceId, message.DisplayName, message.ApprovedAt));
        }
        MonitoredService? existing = await db.Services.FromSql($"SELECT * FROM [service].[Services] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {message.ServiceId}")
            .SingleOrDefaultAsync(token);
        if (existing is null)
        {
            MonitoredService service = MonitoredService.FromResource(message.ServiceId, message.SourceId, message.ServiceKey,
                message.Environment, message.DisplayName, message.ApprovedAt, message.ServiceNamespace);
            // A delayed approval must not reopen collection before current resource state is checked.
            service.Revoke(message.ApprovedAt);
            db.Services.Add(service);
            await db.SaveChangesAsync(token);
        }
        await tx.CommitAsync(token);
        await projection.ApplyAsync(message.ServiceId, (id, ct) => LoadAsync(resources, id, ct), token);
    }

    public static Task Handle(ApplicationStateChanged message, HttpClient resources, ApplicationStateProjection projection, CancellationToken token) =>
        projection.ApplyAsync(message.ServiceId, (id, ct) => LoadAsync(resources, id, ct), token);

    private static async Task<ManagedServiceSummary?> LoadAsync(HttpClient resources, Guid id, CancellationToken token)
    {
        using HttpResponseMessage response = await resources.GetAsync($"internal/v1/application-services/{id:D}", token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ManagedServiceSummary>(cancellationToken: token);
    }
}
