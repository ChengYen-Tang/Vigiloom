using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Net.Http.Json;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Resources.Application;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;

namespace Vigiloom.Resources.DeploymentLinks;

/// <summary>Manages resource-owned deployment links using instance information from observability.</summary>
internal sealed class ResourceDeploymentLinks(IDbContextFactory<ResourceDeploymentLinksDbContext> links,
    IDbContextFactory<ResourcesDbContext> resources, HttpClient observability,
    IApplicationSourceVerifier sources, EventAuditWriter audit)
{
    public async Task<DeploymentLinkPage?> ListAsync(Guid serviceId, int page, CancellationToken token)
    {
        if (serviceId.Version != 7 || page is < 1 or > 1000) throw new ArgumentException("Invalid service or page.");
        await using ResourcesDbContext db = await resources.CreateDbContextAsync(token);
        ApplicationService? service = await db.ApplicationServices.AsNoTracking().SingleOrDefaultAsync(x => x.Id == serviceId, token);
        if (service is null) return null;
        Guid[] ids = await observability.GetFromJsonAsync<Guid[]>($"internal/v1/instance-admin/services/{serviceId:D}/ids", token)
            ?? throw new InvalidOperationException("Instance identifiers are unavailable.");
        await using ResourceDeploymentLinksDbContext store = await links.CreateDbContextAsync(token);
        DeploymentLink[] rows = await store.Links.AsNoTracking().Where(x => ids.Contains(x.ServiceInstanceId) && x.EndedAt == null)
            .OrderBy(x => x.RowId).Skip((page - 1) * 50).Take(51).ToArrayAsync(token);
        DeploymentLink[] shown = rows.Take(50).ToArray();
        Guid[] deviceIds = shown.Select(x => x.DeviceId).Distinct().ToArray();
        Dictionary<Guid, Device>? devices = await db.Devices.AsNoTracking().Where(x => deviceIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, token);
        using HttpResponseMessage response = await observability.PostAsJsonAsync($"internal/v1/instance-admin/services/{serviceId:D}/lookup", shown.Select(x => x.ServiceInstanceId).Distinct().ToArray(), token);
        response.EnsureSuccessStatusCode();
        Dictionary<Guid, ServiceInstanceSummary>? instances = (await response.Content.ReadFromJsonAsync<ServiceInstanceSummary[]>(cancellationToken: token)
            ?? throw new InvalidOperationException("Instance details are unavailable.")).ToDictionary(x => x.Id);
        Contracts.Resources.ApplicationSourceStatus? source = await sources.GetAsync(service.SourceId, token);
        List<DeploymentLinkView> visible = new(shown.Length);
        foreach (DeploymentLink link in shown)
        {
            if (!devices.TryGetValue(link.DeviceId, out Device? device) || !instances.TryGetValue(link.ServiceInstanceId, out ServiceInstanceSummary? instance))
                continue;
            visible.Add(new(link.Id, device.Id, device.Name, instance.Id, instance.ExternalInstanceId, link.Evidence,
                link.StartedAt, Convert.ToBase64String(link.Version), device.IsArchived, instance.RetiredAt != null,
                !source.Active, service.RevokedAt != null));
        }
        return new(visible, rows.Length > 50 && page < 1000);
    }

    public async Task<DeploymentLinkMutationResult> CreateAsync(Guid serviceId, CreateDeploymentLinkCommand command, CancellationToken token)
    {
        CreateDeploymentLink input = command.Input;
        if (serviceId.Version != 7 || command.ActorId.Version != 7 || input.DeviceId.Version != 7 || input.ServiceInstanceId.Version != 7 ||
            string.IsNullOrWhiteSpace(input.Evidence) || input.Evidence.Trim().Length > 512) return new(DeploymentLinkMutationStatus.Invalid);
        await using ResourcesDbContext resourcesDb = await resources.CreateDbContextAsync(token);
        ApplicationService? service = await resourcesDb.ApplicationServices.AsNoTracking().SingleOrDefaultAsync(x => x.Id == serviceId, token);
        if (service is null) return new(DeploymentLinkMutationStatus.NotFound);
        if (service.RevokedAt != null || !(await sources.GetAsync(service.SourceId, token)).Active) return new(DeploymentLinkMutationStatus.Conflict);
        await using ResourceDeploymentLinksDbContext db = await links.CreateDbContextAsync(token);
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        resourcesDb.Database.SetDbConnection(db.Database.GetDbConnection());
        await resourcesDb.Database.UseTransactionAsync(tx.GetDbTransaction(), token);
        ApplicationService? currentService = await resourcesDb.ApplicationServices.FromSqlInterpolated($"SELECT * FROM [resources].[ApplicationServices] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {serviceId}").SingleOrDefaultAsync(token);
        if (currentService is null) return new(DeploymentLinkMutationStatus.NotFound);
        if (currentService.RevokedAt != null || currentService.ArchivedAt != null) return new(DeploymentLinkMutationStatus.Conflict);
        // Serialize the final existence check with cleanup of this service's instance links.
        using HttpResponseMessage response = await observability.PostAsJsonAsync($"internal/v1/instance-admin/services/{serviceId:D}/lookup", new[] { input.ServiceInstanceId }, token);
        response.EnsureSuccessStatusCode();
        ServiceInstanceSummary? instance = (await response.Content.ReadFromJsonAsync<ServiceInstanceSummary[]>(cancellationToken: token))?.SingleOrDefault();
        if (instance is null) return new(DeploymentLinkMutationStatus.NotFound);
        if (instance.RetiredAt != null) return new(DeploymentLinkMutationStatus.Conflict);
        Device? device = await resourcesDb.Devices.FromSqlInterpolated($"SELECT * FROM [resources].[Devices] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {input.DeviceId}").SingleOrDefaultAsync(token);
        if (device is null) return new(DeploymentLinkMutationStatus.NotFound);
        if (device.IsArchived) return new(DeploymentLinkMutationStatus.Conflict);
        DateTimeOffset now = await NowAsync(db, token);
        if (await db.Links.Where(x => x.DeviceId == input.DeviceId && x.ServiceInstanceId == input.ServiceInstanceId).MaxAsync(x => x.EndedAt, token) > now)
            return new(DeploymentLinkMutationStatus.Conflict);
        DeploymentLink link = new(input.DeviceId, input.ServiceInstanceId, command.ActorId, input.Evidence, now);
        db.Links.Add(link);
        try { await db.SaveChangesAsync(token); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 }) { return new(DeploymentLinkMutationStatus.Conflict); }
        await audit.AppendAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
            new OperationAudit(command.ActorId, link.Id, now, new DeploymentLinkChanged(DeploymentLinkAction.Created, link.DeviceId, link.ServiceInstanceId)), token);
        await tx.CommitAsync(token);
        return new(DeploymentLinkMutationStatus.Saved, link.Id);
    }

    public async Task<DeploymentLinkMutationStatus> EndAsync(Guid serviceId, Guid id, EndDeploymentLinkCommand command, CancellationToken token)
    {
        if (serviceId.Version != 7 || id.Version != 7 || command.ActorId.Version != 7) return DeploymentLinkMutationStatus.Invalid;
        byte[] expected;
        try { expected = Convert.FromBase64String(command.Input.Version ?? ""); }
        catch (FormatException) { return DeploymentLinkMutationStatus.Invalid; }
        if (expected.Length != 8) return DeploymentLinkMutationStatus.Invalid;
        await using ResourceDeploymentLinksDbContext db = await links.CreateDbContextAsync(token);
        Guid? identity = await db.Links.AsNoTracking().Where(x => x.Id == id).Select(x => (Guid?)x.ServiceInstanceId).SingleOrDefaultAsync(token);
        if (identity is null) return DeploymentLinkMutationStatus.NotFound;
        using HttpResponseMessage response = await observability.PostAsJsonAsync($"internal/v1/instance-admin/services/{serviceId:D}/lookup", new[] { identity.Value }, token);
        response.EnsureSuccessStatusCode();
        if ((await response.Content.ReadFromJsonAsync<ServiceInstanceSummary[]>(cancellationToken: token))?.Length != 1)
            return DeploymentLinkMutationStatus.NotFound;
        await using IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token);
        DeploymentLink? link = await db.Links.FromSqlInterpolated($"SELECT * FROM [resources].[DeploymentLinks] WITH (UPDLOCK, HOLDLOCK) WHERE [Id] = {id}").SingleOrDefaultAsync(token);
        if (link is null) return DeploymentLinkMutationStatus.NotFound;
        if (link.EndedAt != null || !expected.AsSpan().SequenceEqual(link.Version)) return DeploymentLinkMutationStatus.Conflict;
        DateTimeOffset now = await NowAsync(db, token);
        if (now < link.StartedAt) return DeploymentLinkMutationStatus.Conflict;
        link.End(now);
        await db.SaveChangesAsync(token);
        await audit.AppendAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(),
            new OperationAudit(command.ActorId, link.Id, now, new DeploymentLinkChanged(DeploymentLinkAction.Ended, link.DeviceId, link.ServiceInstanceId)), token);
        await tx.CommitAsync(token);
        return DeploymentLinkMutationStatus.Saved;
    }

    private static Task<DateTimeOffset> NowAsync(ResourceDeploymentLinksDbContext db, CancellationToken token) =>
        db.Database.SqlQueryRaw<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00') AS [Value]").SingleAsync(token);
}
