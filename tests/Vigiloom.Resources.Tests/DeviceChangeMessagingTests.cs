using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Data.SqlClient;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Resources.Application;
using Vigiloom.Resources.Application.AgentPackages;
using Vigiloom.Resources.Application.Publishing;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Resources.AgentPackages;

namespace Vigiloom.Resources.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class DeviceChangeMessagingTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task CommittedDeviceCreatesWorkForNetworkAndAgentServices()
    {
        string suffix = Guid.CreateVersion7().ToString("N");
        string networkQueue = "vigiloom-test-network-" + suffix;
        string agentQueue = "vigiloom-test-agent-" + suffix;
        string auditQueue = "vigiloom-test-audit-" + suffix;
        string observabilityQueue = "vigiloom-test-observation-" + suffix;
        TestSources? sources = new();
        {
            await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
            {
                HostApplicationBuilder builder = Host.CreateApplicationBuilder();
                builder.Services.AddModuleSqlServer<ResourcesDbContext>(database.ConnectionString, "resources");
                builder.Services.AddSingleton(TimeProvider.System);
                builder.Services.AddScoped<DeviceManagement>();
                builder.Services.AddScoped<DeviceChangeOutbox>();
                builder.Services.AddScoped<GroupManagement>();
                builder.Services.AddScoped<GroupAuditOutbox>();
                builder.Services.AddSingleton<IApplicationSourceVerifier>(sources);
                builder.Services.AddScoped<ApplicationDiscovery>();
                builder.Services.AddScoped<ApplicationRegistration>();
                builder.Services.AddScoped<SelfServiceRegistration>();
                builder.Services.AddScoped<ApplicationLifecycle>();
                builder.Services.AddScoped<ApplicationCatalog>();
                builder.Services.AddScoped<AgentAssignments>();
                builder.Services.AddScoped<PublicTemplates>();
                builder.Services.AddScoped<TemplateChanges>();
                builder.Services.AddScoped<PublishedPolicies>();
                builder.Services.AddScoped<PublicationSettingsManager>();
                builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                builder.Services.AddSingleton<IPackageLibraryTransport, CachedPackages>();
                builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Work:NetworkQueue"] = networkQueue, ["Work:AgentQueue"] = agentQueue,
                    ["Work:AuditQueue"] = auditQueue, ["Work:ObservabilityQueue"] = observabilityQueue
                });
                builder.Services.AddScoped<IOutboxHandler, TestTemporalOutboxHandler>();
                builder.Services.AddScoped<OutboxWriter>();
                builder.Services.AddScoped<Vigiloom.Infrastructure.Messaging.EventOutbox>();
                builder.Services.AddScoped<ResourceWork>();
                using IHost host = builder.Build();
                await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                    await db.Database.MigrateAsync(token);
                DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                    sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
                await using (SchedulingDbContext scheduling = new(schedulingOptions)) await scheduling.Database.MigrateAsync(token);
                await host.StartAsync(token);
                try
                {
                    Guid id;
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        DeviceResult? result = await scope.ServiceProvider.GetRequiredService<DeviceManagement>()
                            .CreateAsync(new DeviceInput("Host", "host.example", [], true), Guid.CreateVersion7(), token);
                        Assert.AreEqual(DeviceResultStatus.Success, result.Status);
                        id = result.Device!.Id;
                    }
                    TestWorkQueue channel = new(database.ConnectionString);
                    using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    foreach (string? queue in new[] { networkQueue, agentQueue })
                    {
                        TestWorkMessage? message;
                        while ((message = await channel.BasicGetAsync(queue, autoAck: true, cancellationToken: timeout.Token)) is null)
                            await Task.Delay(100, timeout.Token);
                        Assert.Contains(id.ToString("D"), System.Text.Encoding.UTF8.GetString(message.Body.Span));
                    }
                    Guid groupId;
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        GroupManagement groups = scope.ServiceProvider.GetRequiredService<GroupManagement>();
                        GroupResult? created = await groups.CreateAsync(new GroupInput("Servers", null), Guid.CreateVersion7(), token);
                        Assert.AreEqual(GroupResultStatus.Success, created.Status);
                        groupId = created.Group!.Id;
                    }
                    TestWorkMessage? groupMessage;
                    while ((groupMessage = await channel.BasicGetAsync(auditQueue, autoAck: true, cancellationToken: timeout.Token)) is null)
                        await Task.Delay(100, timeout.Token);
                    Assert.Contains(groupId.ToString("D"), System.Text.Encoding.UTF8.GetString(groupMessage.Body.Span));
                    await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                        Assert.IsTrue(await db.Groups.AnyAsync(x => x.Id == groupId, token));
                    RegisterApplicationRequest registration = new(Guid.CreateVersion7(), "manual-orders", "production", "Orders", "", Guid.CreateVersion7());
                    RegisterApplicationResult? registered;
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        await using (ResourcesDbContext db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                        {
                            db.ApplicationCandidates.Add(new(registration.SourceId, registration.ServiceKey, registration.Environment,
                                registration.DisplayName, registration.ServiceNamespace, DateTimeOffset.UtcNow));
                            await db.SaveChangesAsync(token);
                        }
                        ApplicationRegistration register = scope.ServiceProvider.GetRequiredService<ApplicationRegistration>();
                        registered = await register.RegisterAsync(registration, token);
                        Assert.IsNotNull(registered);
                        Assert.IsTrue(registered.Created);
                        RegisterApplicationResult? repeated = await register.RegisterAsync(registration, token);
                        Assert.AreEqual(registered.ServiceId, repeated?.ServiceId);
                        Assert.IsFalse(repeated!.Created);
                        await using ResourcesDbContext check = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token);
                        Assert.IsFalse(await check.ApplicationCandidates.AnyAsync(x => x.SourceId == registration.SourceId, token));
                    }
                    foreach (string? queue in new[] { auditQueue, observabilityQueue })
                    {
                        TestWorkMessage? message;
                        while ((message = await channel.BasicGetAsync(queue, autoAck: true, cancellationToken: timeout.Token)) is null)
                            await Task.Delay(100, timeout.Token);
                        Assert.Contains(registered.ServiceId.ToString("D"), System.Text.Encoding.UTF8.GetString(message.Body.Span));
                    }
                    RegisterApplicationRequest otherRegistration = new(Guid.CreateVersion7(), "orders", "production", "Orders", "", Guid.CreateVersion7());
                    Guid serviceId;
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        ApplicationRegistration register = scope.ServiceProvider.GetRequiredService<ApplicationRegistration>();
                        sources.Active = false;
                        Assert.IsNull(await register.RegisterAsync(otherRegistration, token));
                        sources.Active = true;
                        RegisterApplicationResult? result = await register.RegisterAsync(otherRegistration, token);
                        Assert.IsNotNull(result);
                        serviceId = result.ServiceId;
                    }
                    foreach (string? queue in new[] { auditQueue, observabilityQueue })
                    {
                        TestWorkMessage? message;
                        while ((message = await channel.BasicGetAsync(queue, autoAck: true, cancellationToken: timeout.Token)) is null)
                            await Task.Delay(100, timeout.Token);
                        Assert.Contains(serviceId.ToString("D"), System.Text.Encoding.UTF8.GetString(message.Body.Span));
                    }
                    ApplicationObservation ownService = new(Guid.CreateVersion7(), "Vigiloom.Resources", "production", "Resources", "");
                    Guid? ownId;
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                        ownId = await scope.ServiceProvider.GetRequiredService<SelfServiceRegistration>().RegisterAsync(ownService, token);
                    Assert.IsNotNull(ownId);
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                        Assert.AreEqual(ownId, await scope.ServiceProvider.GetRequiredService<SelfServiceRegistration>().RegisterAsync(ownService, token));
                    await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                    {
                        Group self = await db.Groups.SingleAsync(g => g.Name == "Self", token);
                        Assert.AreEqual(1, await db.ServiceGroups.CountAsync(m => m.GroupId == self.Id && m.ServiceId == ownId, token));
                        Assert.AreEqual(1, await db.ApplicationServices.CountAsync(s => s.Id == ownId, token));
                    }
                    TestWorkMessage? ownMessage;
                    while ((ownMessage = await channel.BasicGetAsync(observabilityQueue, autoAck: true, cancellationToken: timeout.Token)) is null)
                        await Task.Delay(100, timeout.Token);
                    Assert.Contains(ownId.Value.ToString("D"), System.Text.Encoding.UTF8.GetString(ownMessage.Body.Span));
                    Guid agentId = Guid.CreateVersion7();
                    Guid packageId = Guid.CreateVersion7();
                    Guid olderPackageId = Guid.CreateVersion7();
                    await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                    {
                        db.Agents.Add(new RegisteredAgent { Id = agentId, DeviceId = id, Verifier = new byte[32], CreatedAt = DateTimeOffset.UtcNow });
                        db.AgentPackages.Add(new AgentPackage { Id = packageId, Version = "1.2.3", RuntimeIdentifier = "win-x64",
                            Sha256 = new string('a', 64), ManifestSha256 = new string('b', 64), Size = 123 });
                        db.AgentPackages.Add(new AgentPackage { Id = olderPackageId, Version = "1.1.0", RuntimeIdentifier = "win-x64",
                            Sha256 = new string('c', 64), ManifestSha256 = new string('d', 64), Size = 123 });
                        await db.SaveChangesAsync(token);
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        AgentAssignments assignments = scope.ServiceProvider.GetRequiredService<AgentAssignments>();
                        Assert.AreEqual(VersionAssignmentResult.Saved, await assignments.SetAsync(agentId,
                            new AgentVersionAssignmentCommand(packageId, "", Guid.CreateVersion7()), token));
                        AgentVersionTarget? target = await assignments.GetTargetAsync(agentId, token);
                        Assert.IsNotNull(target);
                        Assert.AreEqual(packageId, target.PackageId);
                        Assert.AreEqual("1.2.3", target.PackageVersion);
                    }
                    using (CancellationTokenSource notificationTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        notificationTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                        TestWorkMessage? assignmentMessage;
                        while ((assignmentMessage = await channel.BasicGetAsync(agentQueue, autoAck: true, cancellationToken: notificationTimeout.Token)) is null)
                            await Task.Delay(100, notificationTimeout.Token);
                        Assert.Contains(agentId.ToString("D"), System.Text.Encoding.UTF8.GetString(assignmentMessage.Body.Span));
                        TestWorkMessage? assignmentAudit;
                        while ((assignmentAudit = await channel.BasicGetAsync(auditQueue, autoAck: true, cancellationToken: notificationTimeout.Token)) is null)
                            await Task.Delay(100, notificationTimeout.Token);
                        Assert.Contains(agentId.ToString("D"), System.Text.Encoding.UTF8.GetString(assignmentAudit.Body.Span));
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        AgentAssignments assignments = scope.ServiceProvider.GetRequiredService<AgentAssignments>();
                        AgentVersionTarget? current = await assignments.GetTargetAsync(agentId, token);
                        Assert.IsNotNull(current);
                        Assert.AreEqual(VersionAssignmentResult.Saved, await assignments.SetAsync(agentId,
                            new AgentVersionAssignmentCommand(olderPackageId, current.Revision, Guid.CreateVersion7()), token));
                        AgentVersionTarget? rollback = await assignments.GetTargetAsync(agentId, token);
                        Assert.IsNotNull(rollback);
                        Assert.AreEqual(olderPackageId, rollback.PackageId);
                        Assert.AreEqual("1.1.0", rollback.PackageVersion);
                        Assert.AreNotEqual(current.UpdateId, rollback.UpdateId);
                    }
                    Assert.IsNotNull(await channel.BasicGetAsync(agentQueue, autoAck: true, cancellationToken: token));
                    Assert.IsNotNull(await channel.BasicGetAsync(auditQueue, autoAck: true, cancellationToken: token));
                    Guid actor = Guid.CreateVersion7();
                    PublicationTemplateItem template;
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        TemplateOperationResult<PublicationTemplateItem> created = await scope.ServiceProvider.GetRequiredService<PublicTemplates>().CreateAsync(new CreatePublicationTemplate("Default", true, false, 3), actor, token);
                        Assert.AreEqual(TemplateOperationStatus.Success, created.Status);
                        Assert.IsNotNull(created.Value);
                        template = created.Value;
                        Assert.IsTrue(template.HistoryReady);
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        PublicTemplates templates = scope.ServiceProvider.GetRequiredService<PublicTemplates>();
                        TemplateOperationResult<PublicationTemplateItem> result = await templates.SetDefaultAsync(template.Id, new SetDefaultPublicationTemplate(template.Version), actor, token);
                        Assert.AreEqual(TemplateOperationStatus.Success, result.Status);
                        Assert.IsNotNull(result.Value);
                        template = result.Value;
                        Assert.IsTrue((await templates.GetAsync(null, true, token))?.IsDefault);
                    }
                    using (CancellationTokenSource auditTimeout = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        auditTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                        for (int i = 0; i < 2; i++)
                        {
                            TestWorkMessage? message;
                            while ((message = await channel.BasicGetAsync(auditQueue, autoAck: true, cancellationToken: auditTimeout.Token)) is null)
                                await Task.Delay(100, auditTimeout.Token);
                            Assert.Contains(template.Id.ToString("D"), System.Text.Encoding.UTF8.GetString(message.Body.Span));
                        }
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        PublicationSettingsManager settings = scope.ServiceProvider.GetRequiredService<PublicationSettingsManager>();
                        PublicationSettings? current = await settings.GetAsync(PublicationResourceKind.Device, id, token);
                        Assert.IsNotNull(current);
                        PublicationSaveResult result = await settings.SetAsync(PublicationResourceKind.Device, id,
                            new PublicationChange(true, PublicationPolicy.TemplateVersion, current.Version, template.Id, template.Version), actor, token);
                        Assert.AreEqual(PublicationSaveStatus.Updated, result.Status);
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        PublishedPolicies policies = scope.ServiceProvider.GetRequiredService<PublishedPolicies>();
                        Assert.IsNull(await policies.DeviceAsync(id, token));
                        await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                        {
                            Group listing = await db.Groups.SingleAsync(g => g.Id == groupId, token);
                            listing.SetPublication(true, PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
                            db.DeviceGroups.Add(new(groupId, id));
                            await db.SaveChangesAsync(token);
                        }
                        PublishedDevicePolicy? publicDevice = await policies.DeviceAsync(id, token);
                        Assert.AreEqual("Host", publicDevice?.Name);
                        Assert.AreEqual("host.example", publicDevice?.Target);
                        Assert.IsTrue(publicDevice?.Enabled);
                        Assert.IsTrue(publicDevice?.ShowLatency);
                        Assert.IsFalse(publicDevice?.ShowObservedAt);
                        Assert.IsNotNull(publicDevice?.PublicSince);
                        PublicPage<PublishedDevicePolicy> publishedDevices = await scope.ServiceProvider.GetRequiredService<PublishedPolicies>().DevicesAsync("Host", 1, null, token);
                        Assert.AreEqual(id, publishedDevices.Items.Single().Id);
                        Assert.IsEmpty((await scope.ServiceProvider.GetRequiredService<PublishedPolicies>().DevicesAsync("missing", 1, null, token)).Items);
                    }
                    PublicationTemplateUpdatePreview updatePreview;
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        TemplateOperationResult<PublicationTemplateUpdatePreview> preview = await scope.ServiceProvider.GetRequiredService<TemplateChanges>()
                            .PreviewUpdateAsync(template.Id, new PublicationTemplateUpdate("Updated", true, true, 3), actor, token);
                        Assert.AreEqual(TemplateOperationStatus.Success, preview.Status);
                        Assert.IsNotNull(preview.Value);
                        updatePreview = preview.Value;
                        Assert.AreEqual(1, updatePreview.Impact.Count);
                    }
                    await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                    {
                        Device device = await db.Devices.SingleAsync(d => d.Id == id, token);
                        device.Rename("Updated host", DateTimeOffset.UtcNow);
                        await db.SaveChangesAsync(token);
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        TemplateChanges changes = scope.ServiceProvider.GetRequiredService<TemplateChanges>();
                        TemplateOperationResult<PublicationTemplateItem> stale = await changes.ConfirmUpdateAsync(template.Id, new ConfirmPublicationTemplateUpdate(updatePreview.Confirmation), actor, token);
                        Assert.AreEqual(TemplateOperationStatus.Conflict, stale.Status);
                        TemplateOperationResult<PublicationTemplateUpdatePreview> refreshed = await changes.PreviewUpdateAsync(template.Id, new PublicationTemplateUpdate("Updated", true, true, 3), actor, token);
                        Assert.IsNotNull(refreshed.Value);
                        updatePreview = refreshed.Value;
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        TemplateOperationResult<PublicationTemplateItem> updated = await scope.ServiceProvider.GetRequiredService<TemplateChanges>()
                            .ConfirmUpdateAsync(template.Id, new ConfirmPublicationTemplateUpdate(updatePreview.Confirmation), actor, token);
                        Assert.AreEqual(TemplateOperationStatus.Success, updated.Status);
                        Assert.AreEqual("Updated", updated.Value?.Name);
                    }
                    PublicationTemplateRetirementPreview retirePreview;
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        TemplateOperationResult<PublicationTemplateRetirementPreview> preview = await scope.ServiceProvider.GetRequiredService<TemplateChanges>()
                            .PreviewRetireAsync(template.Id, new PublicationTemplateRetirement(null, null), actor, token);
                        Assert.AreEqual(TemplateOperationStatus.Success, preview.Status);
                        Assert.IsNotNull(preview.Value);
                        retirePreview = preview.Value;
                        Assert.AreEqual(1, retirePreview.Impact.PublicCount);
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        TemplateChanges changes = scope.ServiceProvider.GetRequiredService<TemplateChanges>();
                        Assert.AreEqual(TemplateOperationStatus.Success,
                            await changes.ConfirmRetireAsync(template.Id, new ConfirmPublicationTemplateRetirement(retirePreview.Confirmation), actor, token));
                        Assert.AreEqual(TemplateOperationStatus.NotFound, (await changes.ImpactAsync(template.Id, 1, token)).Status);
                        Assert.IsNull(await scope.ServiceProvider.GetRequiredService<PublishedPolicies>().DeviceAsync(id, token));
                    }
                    Group publicGroup = new("Internal group", DateTimeOffset.UtcNow);
                    await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                    {
                        db.Groups.Add(publicGroup);
                        await db.SaveChangesAsync(token);
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        PublishedPolicies policies = scope.ServiceProvider.GetRequiredService<PublishedPolicies>();
                        Assert.IsNull(await policies.GroupAsync(publicGroup.Id, token));
                        GroupManagement groups = scope.ServiceProvider.GetRequiredService<GroupManagement>();
                        GroupDetails? current = await groups.GetAsync(publicGroup.Id, token);
                        Assert.IsNotNull(current);
                        GroupResult result = await groups.UpdateAsync(publicGroup.Id,
                            new GroupInput("Revised group", "Updated in one save", current.Version) { IsPublic = true }, actor, token);
                        Assert.AreEqual(GroupResultStatus.Success, result.Status);
                        Assert.IsTrue(result.Group!.IsPublic);
                        Assert.AreEqual("Updated in one save", result.Group.Description);
                        PublishedGroupPolicy? published = await policies.GroupAsync(publicGroup.Id, token);
                        Assert.AreEqual("Revised group", published?.Name);
                        Assert.IsFalse(string.IsNullOrEmpty(published?.Version));
                        Assert.AreEqual(GroupResultStatus.Conflict, (await groups.UpdateAsync(publicGroup.Id,
                            new GroupInput("Stale group", null, current.Version) { IsPublic = false }, actor, token)).Status);
                        Assert.AreEqual("Revised group", (await policies.GroupAsync(publicGroup.Id, token))?.Name);
                        Assert.AreEqual(GroupResultStatus.Success, (await groups.UpdateAsync(publicGroup.Id,
                            new GroupInput("Revised group", result.Group.Description, result.Group.Version) { IsPublic = false }, actor, token)).Status);
                        Assert.IsNull(await policies.GroupAsync(publicGroup.Id, token));
                    }
                    ApplicationCandidate candidateService = new(Guid.CreateVersion7(), "billing", "production", "Billing", "", DateTimeOffset.UtcNow);
                    ApplicationService applicationService = new(candidateService, DateTimeOffset.UtcNow);
                    await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                    {
                        db.ApplicationServices.Add(applicationService);
                        await db.SaveChangesAsync(token);
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        PublicationSettingsManager settings = scope.ServiceProvider.GetRequiredService<PublicationSettingsManager>();
                        PublicationSettings? current = await settings.GetAsync(PublicationResourceKind.Service, applicationService.Id, token);
                        Assert.IsNotNull(current);
                        PublicationSaveResult result = await settings.SetAsync(PublicationResourceKind.Service, applicationService.Id,
                            new PublicationChange(true, PublicationPolicy.BaselineVersion, current.Version), actor, token);
                        Assert.AreEqual(PublicationSaveStatus.Updated, result.Status);
                    }
                    await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                    {
                        Group group = await db.Groups.SingleAsync(g => g.Id == publicGroup.Id, token);
                        group.SetPublication(true, PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
                        db.ServiceGroups.Add(new ServiceGroup(group.Id, applicationService.Id));
                        await db.SaveChangesAsync(token);
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        PublishedPolicies policies = scope.ServiceProvider.GetRequiredService<PublishedPolicies>();
                        Assert.AreEqual("Billing", (await policies.ServiceAsync(applicationService.Id, token))?.Name);
                        Assert.AreEqual(applicationService.Id, (await policies.ServicesAsync("Billing", 1, null, token)).Items.Single().Id);
                        Assert.AreEqual(applicationService.Id, (await policies.ServicesAsync(null, 1, publicGroup.Id, token)).Items.Single().Id);
                        PublishedGroupSummary group = (await policies.GroupsAsync("Revised", 1, token)).Items.Single();
                        Assert.AreEqual("Revised group", group.Name);
                        Assert.AreEqual(publicGroup.Id, group.Id);
                        Assert.AreEqual(0, group.DeviceCount);
                        Assert.AreEqual(1, group.ServiceCount);
                        Assert.AreEqual(group, await policies.GroupSummaryAsync(publicGroup.Id, token));
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        PublicationSettingsManager settings = scope.ServiceProvider.GetRequiredService<PublicationSettingsManager>();
                        PublicationSettings? current = await settings.GetAsync(PublicationResourceKind.Service, applicationService.Id, token);
                        Assert.IsNotNull(current);
                        Assert.AreEqual(PublicationSaveStatus.Updated,
                            (await settings.SetAsync(PublicationResourceKind.Service, applicationService.Id,
                                new PublicationChange(false, null, current.Version), actor, token)).Status);
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        PublishedPolicies policies = scope.ServiceProvider.GetRequiredService<PublishedPolicies>();
                        Assert.IsNull(await policies.ServiceAsync(applicationService.Id, token));
                        Assert.AreEqual(publicGroup.Id, (await policies.GroupsAsync("Revised", 1, token)).Items.Single().Id);
                        Assert.AreEqual(0, (await policies.GroupSummaryAsync(publicGroup.Id, token))?.ServiceCount);
                    }
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    {
                        ApplicationLifecycle lifecycle = scope.ServiceProvider.GetRequiredService<ApplicationLifecycle>();
                        ApplicationCatalog catalog = scope.ServiceProvider.GetRequiredService<ApplicationCatalog>();
                        Assert.Contains(s => s.Id == applicationService.Id, (await catalog.ListAsync(1, token)));
                        IDbContextFactory<ResourcesDbContext> contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
                        async Task<string> VersionAsync()
                        {
                            await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
                            return Convert.ToBase64String((await db.ApplicationServices.SingleAsync(s => s.Id == applicationService.Id, token)).Version);
                        }
                        PublicationSettingsManager publication = scope.ServiceProvider.GetRequiredService<PublicationSettingsManager>();
                        PublicationSettings? settings = await publication.GetAsync(PublicationResourceKind.Service, applicationService.Id, token);
                        Assert.IsNotNull(settings);
                        Assert.AreEqual(PublicationSaveStatus.Updated, (await publication.SetAsync(PublicationResourceKind.Service, applicationService.Id,
                            new PublicationChange(true, PublicationPolicy.BaselineVersion, settings.Version), actor, token)).Status);
                        Assert.IsNotNull(await scope.ServiceProvider.GetRequiredService<PublishedPolicies>().ServiceAsync(applicationService.Id, token));
                        Assert.AreEqual(ApplicationStateChangeStatus.Updated, await lifecycle.ChangeAsync(applicationService.Id, new(await VersionAsync(), "stop", actor), token));
                        DateTimeOffset? stoppedAt;
                        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
                            stoppedAt = (await db.ApplicationServices.SingleAsync(s => s.Id == applicationService.Id, token)).RevokedAt;
                        string oldVersion = await VersionAsync();
                        Assert.AreEqual(ApplicationStateChangeStatus.Updated, await lifecycle.ChangeAsync(applicationService.Id, new(oldVersion, "archive", actor), token));
                        Assert.IsNotNull((await catalog.GetAsync(applicationService.Id, token))?.ArchivedAt);
                        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
                            Assert.AreEqual(stoppedAt, (await db.ApplicationServices.SingleAsync(s => s.Id == applicationService.Id, token)).RevokedAt);
                        Assert.AreEqual(ApplicationStateChangeStatus.Conflict, await lifecycle.ChangeAsync(applicationService.Id, new(oldVersion, "restore", actor), token));
                        Assert.IsNull(await scope.ServiceProvider.GetRequiredService<PublishedPolicies>().ServiceAsync(applicationService.Id, token));
                        Assert.AreEqual(ApplicationStateChangeStatus.Updated, await lifecycle.ChangeAsync(applicationService.Id, new(await VersionAsync(), "restore", actor), token));
                        sources.Active = false;
                        Assert.AreEqual(ApplicationStateChangeStatus.SourceUnavailable, await lifecycle.ChangeAsync(applicationService.Id, new(await VersionAsync(), "resume", actor), token));
                        sources.Active = true;
                        Assert.AreEqual(ApplicationStateChangeStatus.Updated, await lifecycle.ChangeAsync(applicationService.Id, new(await VersionAsync(), "resume", actor), token));
                        string versionBeforeRelink = await VersionAsync();
                        Assert.AreEqual(ApplicationStateChangeStatus.Conflict, await lifecycle.ChangeAsync(applicationService.Id,
                            new(versionBeforeRelink, "relink", actor, applicationService.SourceId), token));
                        Guid availableSource = Guid.CreateVersion7();
                        Assert.AreEqual(ApplicationStateChangeStatus.Updated, await lifecycle.ChangeAsync(applicationService.Id,
                            new(versionBeforeRelink, "relink", actor, availableSource), token));
                        Assert.AreEqual(availableSource, (await catalog.GetAsync(applicationService.Id, token))?.SourceId);
                        Assert.AreEqual(ApplicationStateChangeStatus.Conflict, await lifecycle.ChangeAsync(applicationService.Id,
                            new(versionBeforeRelink, "relink", actor, Guid.CreateVersion7()), token));
                    }
                    Device rolledBack = new("Rollback", "rollback.example", true, DateTimeOffset.UtcNow);
                    await using (AsyncServiceScope scope = host.Services.CreateAsyncScope())
                    await using (ResourcesDbContext db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                    await using (Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx = await db.Database.BeginTransactionAsync(token))
                    {
                        db.Devices.Add(rolledBack);
                        await db.SaveChangesAsync(token);
                        db.DeviceGroups.Add(new DeviceGroup(Guid.CreateVersion7(), rolledBack.Id));
                        await Assert.ThrowsAsync<DbUpdateException>(() => scope.ServiceProvider.GetRequiredService<DeviceChangeOutbox>().CommitAsync(db, rolledBack, token));
                    }
                    await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token))
                        Assert.IsFalse(await db.Devices.AnyAsync(x => x.Id == rolledBack.Id, token));
                    Assert.IsNull(await channel.BasicGetAsync(networkQueue, autoAck: true, cancellationToken: token));
                    Assert.IsNull(await channel.BasicGetAsync(agentQueue, autoAck: true, cancellationToken: token));
                }
                finally { await host.StopAsync(CancellationToken.None); }
            }, TestContext.CancellationToken);
        }

    }

    private sealed record TestWorkMessage(ReadOnlyMemory<byte> Body);

    private sealed class TestWorkQueue(string connectionString)
    {
        private readonly Dictionary<string, long> offsets = new(StringComparer.Ordinal);
        public async Task<TestWorkMessage?> BasicGetAsync(string queue, bool autoAck, CancellationToken cancellationToken)
        {
            await using SqlConnection connection = new(connectionString);
            await connection.OpenAsync(cancellationToken);
            await using SqlCommand command = connection.CreateCommand();
            command.CommandText = """
                SELECT TOP (1) RowId, Payload FROM scheduling.Outbox
                WHERE RowId > @offset AND MessageType = 'rabbitmq.service-event' AND
                  ((@kind = 'network' AND JSON_VALUE(Payload, '$.Kind') = 'NetworkDeviceChanged') OR
                   (@kind = 'agent' AND JSON_VALUE(Payload, '$.Kind') IN ('AgentDeviceChanged', 'AgentAssignmentChanged', 'AgentRegistrationChanged')) OR
                   (@kind = 'observation' AND JSON_VALUE(Payload, '$.Kind') IN ('ApplicationApproved', 'ApplicationStateChanged', 'ApplicationPublicationChanged')) OR
                   (@kind = 'audit' AND JSON_VALUE(Payload, '$.Kind') IN ('GroupAuditRecorded', 'AgentRegistrationAudit', 'AgentVersionAssignmentAudit', 'PublicTemplateAuditRecorded', 'PublicationSettingAudit', 'ApplicationApprovalAudit', 'ApplicationStateAudit')))
                ORDER BY RowId
                """;
            command.Parameters.AddWithValue("@offset", offsets.GetValueOrDefault(queue));
            command.Parameters.AddWithValue("@kind", queue.Contains("-network-", StringComparison.Ordinal) ? "network" :
                queue.Contains("-agent-", StringComparison.Ordinal) ? "agent" :
                queue.Contains("-observation-", StringComparison.Ordinal) ? "observation" : "audit");
            await using SqlDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            if (autoAck) offsets[queue] = reader.GetInt64(0);
            return new TestWorkMessage(System.Text.Encoding.UTF8.GetBytes(reader.GetString(1)));
        }
    }

    private sealed class TestSources : IApplicationSourceVerifier
    {
        public bool Active { get; set; } = true;
        public Task<ApplicationSourceStatus> GetAsync(Guid sourceId, CancellationToken token) => Task.FromResult(new ApplicationSourceStatus(Active, "Source"));
    }

    private sealed class CachedPackages : IPackageLibraryTransport
    {
        public bool IsCached(string archiveHash, string manifestHash) => true;
        public Task SaveAsync(string version, AgentReleaseAsset asset, string manifestHash, byte[] manifest, GitHubAgentReleases github, CancellationToken token) => throw new NotSupportedException();
        public Task<byte[]?> ReadManifestAsync(string hash, CancellationToken token) => throw new NotSupportedException();
        public Task<Stream?> OpenCachedAsync(string hash, long size, CancellationToken token) => throw new NotSupportedException();
        public Task RemoveCachedAsync(string archiveHash, string manifestHash, IReadOnlyList<string> otherManifests, CancellationToken token) => throw new NotSupportedException();
    }
}
