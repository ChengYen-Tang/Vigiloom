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
        await using var scope = host.Services.CreateAsyncScope();
        var templates = scope.ServiceProvider.GetRequiredService<PublicTemplates>();
        var actor = Guid.CreateVersion7();
        Assert.AreEqual(TemplateOperationStatus.Invalid, (await templates.CreateAsync(new("Invalid", true, true, 8), actor, token)).Status);
        var before = DateTimeOffset.UtcNow.AddSeconds(-2);
        var first = (await templates.CreateAsync(new("Network", true, true, 1), actor, token)).Value!;
        Assert.IsNotNull(first);
        Assert.IsTrue(first.HistoryReady);
        Assert.AreEqual(TemplateOperationStatus.Conflict, (await templates.CreateAsync(new("network", false, false), actor, token)).Status);
        var second = (await templates.CreateAsync(new("Servers", false, true), actor, token)).Value!;
        var initial = (await templates.SetDefaultAsync(first.Id, new(first.Version), actor, token)).Value!;
        var contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            var start = (await db.PublicTemplates.SingleAsync(x => x.Id == first.Id, token)).HistorySince;
            Assert.IsNotNull(start);
            Assert.IsGreaterThanOrEqualTo(before, start.Value);
        }
        var device = new Device("Router", "router.example", false, DateTimeOffset.UtcNow);
        device.SetTemplatePublication("Public router", first.Id, false, DateTimeOffset.UtcNow);
        await using (var db = await contexts.CreateDbContextAsync(token)) { db.Devices.Add(device); await db.SaveChangesAsync(token); }
        var changed = await templates.SetDefaultAsync(second.Id, new(second.Version, first.Id, initial.Version), actor, token);
        Assert.AreEqual(TemplateOperationStatus.Success, changed.Status);
        Assert.AreEqual(second.Id, (await templates.GetAsync(null, true, token))?.Id);
        await using var result = await contexts.CreateDbContextAsync(token);
        Assert.AreEqual(first.Id, (await result.Devices.SingleAsync(x => x.Id == device.Id, token)).PublicTemplateId);
    });

    [TestMethod]
    public Task CreateRollsBackWhenAuditWorkCannotBeSaved() => WithHostAsync(async (host, token) =>
    {
        var contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        await using (var db = await contexts.CreateDbContextAsync(token))
            await db.Database.ExecuteSqlRawAsync("DROP TABLE scheduling.Outbox", token);
        await using var scope = host.Services.CreateAsyncScope();
        var templates = scope.ServiceProvider.GetRequiredService<PublicTemplates>();
        await Assert.ThrowsAsync<SqlException>(() => templates.CreateAsync(new("Rollback", true, true), Guid.CreateVersion7(), token));
        await using var verify = await contexts.CreateDbContextAsync(token);
        Assert.IsFalse(await verify.PublicTemplates.AnyAsync(x => x.Name == "Rollback", token));
    });

    [TestMethod]
    public Task PublicationRollsBackWhenAuditWorkCannotBeSaved() => WithHostAsync(async (host, token) =>
    {
        var contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        var device = new Device("Router", "router.example", false, DateTimeOffset.UtcNow);
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            db.Devices.Add(device); await db.SaveChangesAsync(token);
            await db.Database.ExecuteSqlRawAsync("DROP TABLE scheduling.Outbox", token);
        }
        await using var scope = host.Services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<PublicationSettingsManager>();
        var change = new PublicationChange(true, "Public router", PublicationPolicy.BaselineVersion, Convert.ToBase64String(device.Version));
        await Assert.ThrowsAsync<SqlException>(() => manager.SetAsync(PublicationResourceKind.Device, device.Id, change, Guid.CreateVersion7(), token));
        await using var verify = await contexts.CreateDbContextAsync(token);
        Assert.IsFalse((await verify.Devices.SingleAsync(x => x.Id == device.Id, token)).IsPublic);
    });

    [TestMethod]
    public Task ConfirmationRequiresOriginalActorAndRetirementKeepsAssignment() => WithHostAsync(async (host, token) =>
    {
        await using var scope = host.Services.CreateAsyncScope();
        var templates = scope.ServiceProvider.GetRequiredService<PublicTemplates>();
        var changes = scope.ServiceProvider.GetRequiredService<TemplateChanges>();
        var actor = Guid.CreateVersion7();
        var first = (await templates.CreateAsync(new("First", true, false), actor, token)).Value!;
        var second = (await templates.CreateAsync(new("Second", false, true), actor, token)).Value!;
        var selected = (await templates.SetDefaultAsync(first.Id, new(first.Version), actor, token)).Value!;
        var contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        var device = new Device("Router", "router.example", false, DateTimeOffset.UtcNow);
        device.SetTemplatePublication("Public router", first.Id, false, DateTimeOffset.UtcNow);
        var group = new Group("Network", DateTimeOffset.UtcNow);
        group.SetPublication(true, "Public network", PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            db.Devices.Add(device);
            db.Groups.Add(group);
            db.DeviceGroups.Add(new(group.Id, device.Id));
            await db.SaveChangesAsync(token);
        }
        var published = new PublishedPolicies(contexts);
        Assert.IsNotNull(await published.DeviceAsync(device.Id, token));
        Assert.HasCount(1, (await published.DevicesAsync(null, 1, group.Id, token)).Items);
        Assert.IsNotNull(await published.GroupSummaryAsync(group.Id, token));
        Assert.HasCount(1, (await published.GroupsAsync(null, 1, token)).Items);
        var preview = (await changes.PreviewUpdateAsync(first.Id, new("Updated", true, true, 2), actor, token)).Value!;
        Assert.AreEqual(TemplateOperationStatus.Invalid, (await changes.ConfirmUpdateAsync(first.Id, new(preview.Confirmation), Guid.CreateVersion7(), token)).Status);
        Assert.AreEqual(TemplateOperationStatus.Success, (await changes.ConfirmUpdateAsync(first.Id, new(preview.Confirmation), actor, token)).Status);
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            foreach (var invalid in new[] { "TEMPLATE-V1", "template-v1 " })
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [resources].[Devices] SET [PublicPolicyVersion] = {invalid} WHERE [Id] = {device.Id}", token);
                Assert.IsNull(await published.DeviceAsync(device.Id, token));
                Assert.IsEmpty((await published.DevicesAsync(null, 1, group.Id, token)).Items);
                Assert.IsNull(await published.GroupSummaryAsync(group.Id, token));
                Assert.IsEmpty((await published.GroupsAsync(null, 1, token)).Items);
            }
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE [resources].[Devices] SET [PublicPolicyVersion] = {PublicationPolicy.TemplateVersion} WHERE [Id] = {device.Id}", token);
        }
        var retirement = (await changes.PreviewRetireAsync(first.Id, new(second.Id, second.Version), actor, token)).Value!;
        Assert.AreEqual(TemplateOperationStatus.Success, await changes.ConfirmRetireAsync(first.Id, new(retirement.Confirmation), actor, token));
        Assert.IsNull(await published.DeviceAsync(device.Id, token));
        Assert.IsEmpty((await published.DevicesAsync(null, 1, group.Id, token)).Items);
        Assert.IsNull(await published.GroupSummaryAsync(group.Id, token));
        Assert.IsEmpty((await published.GroupsAsync(null, 1, token)).Items);
        Assert.AreEqual(second.Id, (await templates.GetAsync(null, true, token))?.Id);
        await using var result = await contexts.CreateDbContextAsync(token);
        Assert.AreEqual(first.Id, (await result.Devices.SingleAsync(x => x.Id == device.Id, token)).PublicTemplateId);
    });

    [TestMethod]
    public Task ExpiredConfirmationIsRejected()
    {
        var clock = new TestClock { Now = DateTimeOffset.UtcNow };
        return WithHostAsync(async (host, token) =>
        {
            await using var scope = host.Services.CreateAsyncScope();
            var templates = scope.ServiceProvider.GetRequiredService<PublicTemplates>();
            var changes = scope.ServiceProvider.GetRequiredService<TemplateChanges>();
            var actor = Guid.CreateVersion7();
            var template = (await templates.CreateAsync(new("Time limit", true, false), actor, token)).Value!;
            var preview = (await changes.PreviewUpdateAsync(template.Id, new("Changed", true, true), actor, token)).Value!;
            clock.Now = clock.Now.AddMinutes(11);
            Assert.AreEqual(TemplateOperationStatus.Invalid, (await changes.ConfirmUpdateAsync(template.Id, new(preview.Confirmation), actor, token)).Status);
            Assert.AreEqual("Time limit", (await templates.GetAsync(template.Id, false, token))?.Name);
        }, clock);
    }

    [TestMethod]
    public Task PublicationConfirmationCannotApplyToNewerSettings() => WithHostAsync(async (host, token) =>
    {
        var contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        var device = new Device("Router", "router.example", false, DateTimeOffset.UtcNow);
        device.SetPublication(true, "Public router", PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
        await using (var db = await contexts.CreateDbContextAsync(token)) { db.Devices.Add(device); await db.SaveChangesAsync(token); }
        var initialVersion = device.Version.ToArray();
        Assert.IsNotNull(await DevicePublicationPeriod.ConfirmAsync(contexts, device.Id, initialVersion, null, token));
        byte[] laterVersion;
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            var row = await db.Devices.SingleAsync(x => x.Id == device.Id, token);
            row.SetPublication(false, null, null, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
            row.SetPublication(true, "Public again", PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
            laterVersion = row.Version.ToArray();
        }
        Assert.IsNull(await DevicePublicationPeriod.ConfirmAsync(contexts, device.Id, initialVersion, null, token));
        await using (var db = await contexts.CreateDbContextAsync(token))
            Assert.AreEqual(Device.PendingPublicSince, (await db.Devices.SingleAsync(x => x.Id == device.Id, token)).PublicSince);
        Assert.IsNotNull(await DevicePublicationPeriod.ConfirmAsync(contexts, device.Id, laterVersion, null, token));
        await using var verify = await contexts.CreateDbContextAsync(token);
        Assert.AreNotEqual(Device.PendingPublicSince, (await verify.Devices.SingleAsync(x => x.Id == device.Id, token)).PublicSince);
    });

    [TestMethod]
    public Task ApplyingHistoryTemplateAndRevokingPublicationUpdatesTheDevice() => WithHostAsync(async (host, token) =>
    {
        await using var scope = host.Services.CreateAsyncScope();
        var templates = scope.ServiceProvider.GetRequiredService<PublicTemplates>();
        var manager = scope.ServiceProvider.GetRequiredService<PublicationSettingsManager>();
        var contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        var actor = Guid.CreateVersion7();
        var template = (await templates.CreateAsync(new("History", true, true, 7), actor, token)).Value!;
        var device = new Device("Router", "router.example", false, DateTimeOffset.UtcNow);
        await using (var db = await contexts.CreateDbContextAsync(token)) { db.Devices.Add(device); await db.SaveChangesAsync(token); }
        var baseline = await manager.SetAsync(PublicationResourceKind.Device, device.Id,
            new PublicationChange(true, "Public router", PublicationPolicy.BaselineVersion, Convert.ToBase64String(device.Version)), actor, token);
        Assert.AreEqual(PublicationSaveStatus.Updated, baseline.Status);
        var before = DateTimeOffset.UtcNow.AddSeconds(-2);
        var applied = await manager.SetAsync(PublicationResourceKind.Device, device.Id,
            new PublicationChange(true, "Public router", PublicationPolicy.TemplateVersion, baseline.Settings!.Version, template.Id, template.Version), actor, token);
        Assert.AreEqual(PublicationSaveStatus.Updated, applied.Status);
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            var saved = await db.Devices.SingleAsync(x => x.Id == device.Id, token);
            Assert.AreEqual(template.Id, saved.PublicTemplateId);
            Assert.IsNotNull(saved.PublicSince);
            Assert.IsGreaterThanOrEqualTo(before, saved.PublicSince.Value);
            Assert.AreNotEqual(Device.PendingPublicSince, saved.PublicSince.Value);
        }
        var revoked = await manager.SetAsync(PublicationResourceKind.Device, device.Id,
            new PublicationChange(false, null, null, applied.Settings!.Version), actor, token);
        Assert.AreEqual(PublicationSaveStatus.Updated, revoked.Status);
        await using var verify = await contexts.CreateDbContextAsync(token);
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
            var builder = Host.CreateApplicationBuilder();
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
            using var host = builder.Build();
            await using (var db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            var options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (var db = new SchedulingDbContext(options)) await db.Database.MigrateAsync(token);
            await test(host, token);
        }, context.CancellationToken);
}
