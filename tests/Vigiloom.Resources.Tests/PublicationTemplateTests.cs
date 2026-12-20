using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Data.SqlClient;
using Vigiloom.Contracts.Publishing;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Infrastructure.Work;
using Vigiloom.Resources.Application;
using Vigiloom.Resources.Application.Publishing;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Resources.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class PublicationTemplateTests(TestContext context)
{
    [TestMethod]
    public Task CreateAndChangeDefaultPreservesDeviceAssignment() => WithHostAsync(async (host, token) =>
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        PublicTemplates? templates = scope.ServiceProvider.GetRequiredService<PublicTemplates>();
        Guid actor = Guid.CreateVersion7();
        Assert.AreEqual(TemplateOperationStatus.Invalid, (await templates.CreateAsync(new("Invalid", true, true, 8), actor, token)).Status);
        DateTimeOffset before = DateTimeOffset.UtcNow.AddSeconds(-2);
        PublicationTemplateItem? first = (await templates.CreateAsync(new("Network", true, true, 1), actor, token)).Value!;
        Assert.IsNotNull(first);
        Assert.IsTrue(first.HistoryReady);
        Assert.AreEqual(TemplateOperationStatus.Conflict, (await templates.CreateAsync(new("network", false, false), actor, token)).Status);
        PublicationTemplateItem second = (await templates.CreateAsync(new("Servers", false, true), actor, token)).Value!;
        PublicationTemplateItem initial = (await templates.SetDefaultAsync(first.Id, new(first.Version), actor, token)).Value!;
        IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
        {
            DateTimeOffset? start = (await db.PublicTemplates.SingleAsync(x => x.Id == first.Id, token)).HistorySince;
            Assert.IsNotNull(start);
            Assert.IsGreaterThanOrEqualTo(before, start.Value);
        }
        Device device = new("Router", "router.example", false, DateTimeOffset.UtcNow);
        device.SetTemplatePublication(first.Id, false, DateTimeOffset.UtcNow);
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token)) { db.Devices.Add(device); await db.SaveChangesAsync(token); }
        TemplateOperationResult<PublicationTemplateItem> changed = await templates.SetDefaultAsync(second.Id, new(second.Version, first.Id, initial.Version), actor, token);
        Assert.AreEqual(TemplateOperationStatus.Success, changed.Status);
        Assert.AreEqual(second.Id, (await templates.GetAsync(null, true, token))?.Id);
        await using ResourcesDbContext result = await contexts.CreateDbContextAsync(token);
        Assert.AreEqual(first.Id, (await result.Devices.SingleAsync(x => x.Id == device.Id, token)).PublicTemplateId);
    });

    [TestMethod]
    public Task CreateRollsBackWhenAuditWorkCannotBeSaved() => WithHostAsync(async (host, token) =>
    {
        IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
            await db.Database.ExecuteSqlRawAsync("DROP TABLE scheduling.Outbox", token);
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        PublicTemplates templates = scope.ServiceProvider.GetRequiredService<PublicTemplates>();
        await Assert.ThrowsAsync<SqlException>(() => templates.CreateAsync(new("Rollback", true, true), Guid.CreateVersion7(), token));
        await using ResourcesDbContext verify = await contexts.CreateDbContextAsync(token);
        Assert.IsFalse(await verify.PublicTemplates.AnyAsync(x => x.Name == "Rollback", token));
    });

    [TestMethod]
    public Task PublicationRollsBackWhenAuditWorkCannotBeSaved() => WithHostAsync(async (host, token) =>
    {
        IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        Device device = new("Router", "router.example", false, DateTimeOffset.UtcNow);
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
        {
            db.Devices.Add(device); await db.SaveChangesAsync(token);
            await db.Database.ExecuteSqlRawAsync("DROP TABLE scheduling.Outbox", token);
        }
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        PublicationSettingsManager manager = scope.ServiceProvider.GetRequiredService<PublicationSettingsManager>();
        PublicationChange change = new(true, PublicationPolicy.BaselineVersion, Convert.ToBase64String(device.Version));
        await Assert.ThrowsAsync<SqlException>(() => manager.SetAsync(PublicationResourceKind.Device, device.Id, change, Guid.CreateVersion7(), token));
        await using ResourcesDbContext verify = await contexts.CreateDbContextAsync(token);
        Assert.IsFalse((await verify.Devices.SingleAsync(x => x.Id == device.Id, token)).IsPublic);
    });

    [TestMethod]
    public Task ConfirmationRequiresOriginalActorAndRetirementKeepsAssignment() => WithHostAsync(async (host, token) =>
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        PublicTemplates? templates = scope.ServiceProvider.GetRequiredService<PublicTemplates>();
        TemplateChanges? changes = scope.ServiceProvider.GetRequiredService<TemplateChanges>();
        Guid actor = Guid.CreateVersion7();
        PublicationTemplateItem? first = (await templates.CreateAsync(new("First", true, false), actor, token)).Value!;
        PublicationTemplateItem? second = (await templates.CreateAsync(new("Second", false, true), actor, token)).Value!;
        PublicationTemplateItem selected = (await templates.SetDefaultAsync(first.Id, new(first.Version), actor, token)).Value!;
        IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        Device device = new("Router", "router.example", false, DateTimeOffset.UtcNow);
        device.SetTemplatePublication(first.Id, false, DateTimeOffset.UtcNow);
        Group group = new("Network", DateTimeOffset.UtcNow);
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
        {
            db.Devices.Add(device);
            db.Groups.Add(group);
            db.DeviceGroups.Add(new(group.Id, device.Id));
            await db.SaveChangesAsync(token);
        }
        PublishedPolicies published = new(contexts);
        Assert.IsNull(await published.DeviceAsync(device.Id, token));
        Assert.IsEmpty((await published.DevicesAsync(null, 1, null, token)).Items);
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
        {
            Group primary = await db.Groups.SingleAsync(g => g.Id == group.Id, token);
            primary.SetPublication(true, PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
            Group secondary = new("Secondary", DateTimeOffset.UtcNow);
            secondary.SetPublication(true, PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
            db.Groups.Add(secondary);
            db.DeviceGroups.Add(new(secondary.Id, device.Id));
            await db.SaveChangesAsync(token);
            Assert.HasCount(1, (await published.DevicesAsync(null, 1, null, token)).Items);
            secondary.SetPublication(false, null, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
            Assert.IsEmpty((await published.DevicesAsync(null, 1, secondary.Id, token)).Items);
            primary.SetPublication(false, null, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
            Assert.IsNull(await published.DeviceAsync(device.Id, token));
            Assert.IsEmpty((await published.DevicesAsync(null, 1, null, token)).Items);
            primary.SetPublication(true, PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
        }
        Assert.IsNotNull(await published.DeviceAsync(device.Id, token));
        Assert.HasCount(1, (await published.DevicesAsync(null, 1, group.Id, token)).Items);
        Assert.IsNotNull(await published.GroupSummaryAsync(group.Id, token));
        Assert.HasCount(1, (await published.GroupsAsync(null, 1, token)).Items);
        PublicationTemplateUpdatePreview preview = (await changes.PreviewUpdateAsync(first.Id, new("Updated", true, true, 2), actor, token)).Value!;
        Assert.AreEqual(TemplateOperationStatus.Invalid, (await changes.ConfirmUpdateAsync(first.Id, new(preview.Confirmation), Guid.CreateVersion7(), token)).Status);
        Assert.AreEqual(TemplateOperationStatus.Success, (await changes.ConfirmUpdateAsync(first.Id, new(preview.Confirmation), actor, token)).Status);
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
        {
            foreach (string? invalid in new[] { "TEMPLATE-V1", "template-v1 " })
            {
                await db.Database.ExecuteSqlAsync($"UPDATE [resources].[Devices] SET [PublicPolicyVersion] = {invalid} WHERE [Id] = {device.Id}", token);
                Assert.IsNull(await published.DeviceAsync(device.Id, token));
                Assert.IsEmpty((await published.DevicesAsync(null, 1, group.Id, token)).Items);
                Assert.AreEqual(0, (await published.GroupSummaryAsync(group.Id, token))?.DeviceCount);
                Assert.AreEqual(group.Id, (await published.GroupsAsync(null, 1, token)).Items.Single().Id);
            }
            await db.Database.ExecuteSqlAsync($"UPDATE [resources].[Devices] SET [PublicPolicyVersion] = {PublicationPolicy.TemplateVersion} WHERE [Id] = {device.Id}", token);
        }
        PublicationTemplateRetirementPreview retirement = (await changes.PreviewRetireAsync(first.Id, new(second.Id, second.Version), actor, token)).Value!;
        Assert.AreEqual(TemplateOperationStatus.Success, await changes.ConfirmRetireAsync(first.Id, new(retirement.Confirmation), actor, token));
        Assert.IsNull(await published.DeviceAsync(device.Id, token));
        Assert.IsEmpty((await published.DevicesAsync(null, 1, group.Id, token)).Items);
        Assert.AreEqual(0, (await published.GroupSummaryAsync(group.Id, token))?.DeviceCount);
        Assert.AreEqual(group.Id, (await published.GroupsAsync(null, 1, token)).Items.Single().Id);
        Assert.AreEqual(second.Id, (await templates.GetAsync(null, true, token))?.Id);
        await using ResourcesDbContext result = await contexts.CreateDbContextAsync(token);
        Assert.AreEqual(first.Id, (await result.Devices.SingleAsync(x => x.Id == device.Id, token)).PublicTemplateId);
    });

    [TestMethod]
    public Task ExpiredConfirmationIsRejected()
    {
        TestClock? clock = new() { Now = DateTimeOffset.UtcNow };
        return WithHostAsync(async (host, token) =>
        {
            await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
            PublicTemplates? templates = scope.ServiceProvider.GetRequiredService<PublicTemplates>();
            TemplateChanges? changes = scope.ServiceProvider.GetRequiredService<TemplateChanges>();
            Guid actor = Guid.CreateVersion7();
            PublicationTemplateItem? template = (await templates.CreateAsync(new("Time limit", true, false), actor, token)).Value!;
            PublicationTemplateUpdatePreview preview = (await changes.PreviewUpdateAsync(template.Id, new("Changed", true, true), actor, token)).Value!;
            clock.Now = clock.Now.AddMinutes(11);
            Assert.AreEqual(TemplateOperationStatus.Invalid, (await changes.ConfirmUpdateAsync(template.Id, new(preview.Confirmation), actor, token)).Status);
            Assert.AreEqual("Time limit", (await templates.GetAsync(template.Id, false, token))?.Name);
        }, clock);
    }

    [TestMethod]
    public Task PublicationConfirmationCannotApplyToNewerSettings() => WithHostAsync(async (host, token) =>
    {
        IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        Device device = new("Router", "router.example", false, DateTimeOffset.UtcNow);
        device.SetPublication(true, PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token)) { db.Devices.Add(device); await db.SaveChangesAsync(token); }
        byte[] initialVersion = device.Version.ToArray();
        Assert.IsNotNull(await DevicePublicationPeriod.ConfirmAsync(contexts, device.Id, initialVersion, null, token));
        byte[] laterVersion;
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
        {
            Device row = await db.Devices.SingleAsync(x => x.Id == device.Id, token);
            row.SetPublication(false, null, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
            row.SetPublication(true, PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
            laterVersion = row.Version.ToArray();
        }
        Assert.IsNull(await DevicePublicationPeriod.ConfirmAsync(contexts, device.Id, initialVersion, null, token));
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
            Assert.AreEqual(Device.PendingPublicSince, (await db.Devices.SingleAsync(x => x.Id == device.Id, token)).PublicSince);
        Assert.IsNotNull(await DevicePublicationPeriod.ConfirmAsync(contexts, device.Id, laterVersion, null, token));
        await using ResourcesDbContext verify = await contexts.CreateDbContextAsync(token);
        Assert.AreNotEqual(Device.PendingPublicSince, (await verify.Devices.SingleAsync(x => x.Id == device.Id, token)).PublicSince);
    });

    [TestMethod]
    public Task ApplyingHistoryTemplateAndRevokingPublicationUpdatesTheDevice() => WithHostAsync(async (host, token) =>
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        PublicTemplates? templates = scope.ServiceProvider.GetRequiredService<PublicTemplates>();
        PublicationSettingsManager manager = scope.ServiceProvider.GetRequiredService<PublicationSettingsManager>();
        IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        Guid actor = Guid.CreateVersion7();
        PublicationTemplateItem template = (await templates.CreateAsync(new("History", true, true, 7), actor, token)).Value!;
        Device device = new("Router", "router.example", false, DateTimeOffset.UtcNow);
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token)) { db.Devices.Add(device); await db.SaveChangesAsync(token); }
        PublicationSaveResult? baseline = await manager.SetAsync(PublicationResourceKind.Device, device.Id,
            new PublicationChange(true, PublicationPolicy.BaselineVersion, Convert.ToBase64String(device.Version)), actor, token);
        Assert.AreEqual(PublicationSaveStatus.Updated, baseline.Status);
        DateTimeOffset before = DateTimeOffset.UtcNow.AddSeconds(-2);
        PublicationSaveResult? applied = await manager.SetAsync(PublicationResourceKind.Device, device.Id,
            new PublicationChange(true, PublicationPolicy.TemplateVersion, baseline.Settings!.Version, template.Id, template.Version), actor, token);
        Assert.AreEqual(PublicationSaveStatus.Updated, applied.Status);
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
        {
            Device saved = await db.Devices.SingleAsync(x => x.Id == device.Id, token);
            Assert.AreEqual(template.Id, saved.PublicTemplateId);
            Assert.IsNotNull(saved.PublicSince);
            Assert.IsGreaterThanOrEqualTo(before, saved.PublicSince.Value);
            Assert.AreNotEqual(Device.PendingPublicSince, saved.PublicSince.Value);
        }
        PublicationSaveResult revoked = await manager.SetAsync(PublicationResourceKind.Device, device.Id,
            new PublicationChange(false, null, applied.Settings!.Version), actor, token);
        Assert.AreEqual(PublicationSaveStatus.Updated, revoked.Status);
        await using ResourcesDbContext verify = await contexts.CreateDbContextAsync(token);
        Assert.IsFalse((await verify.Devices.SingleAsync(x => x.Id == device.Id, token)).IsPublic);
    });

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private Task WithHostAsync(Func<IHost, CancellationToken, Task> test, TimeProvider? clock = null) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            HostApplicationBuilder builder = Host.CreateApplicationBuilder();
            builder.Services.AddModuleSqlServer<ResourcesDbContext>(database.ConnectionString, "resources");
            builder.Services.AddSingleton(clock ?? TimeProvider.System);
            builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            builder.Services.AddScoped<IOutboxHandler, TestTemporalOutboxHandler>();
            builder.Services.AddScoped<OutboxWriter>();
            builder.Services.AddScoped<Vigiloom.Infrastructure.Messaging.EventOutbox>();
            builder.Services.AddScoped<ResourceWork>();
            builder.Services.AddScoped<PublicTemplates>();
            builder.Services.AddScoped<TemplateChanges>();
            builder.Services.AddScoped<PublicationSettingsManager>();
            using IHost host = builder.Build();
            await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
            await test(host, token);
        }, context.CancellationToken);
}
