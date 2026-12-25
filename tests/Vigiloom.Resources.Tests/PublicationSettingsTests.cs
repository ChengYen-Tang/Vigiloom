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
public sealed class PublicationSettingsTests(TestContext context)
{
    [TestMethod]
    public Task UpgradePreservesOnlyEffectiveDevicePublication() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ResourcesDbContext> options = new DbContextOptionsBuilder<ResourcesDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            await using ResourcesDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Device active = new("Active", "active.example", false, now);
            Device retired = new("Retired", "retired.example", false, now);
            Device missing = new("Missing", "missing.example", false, now);
            Device hidden = new("Private", "private.example", false, now);
            db.Devices.AddRange(active, retired, missing, hidden);
            await db.SaveChangesAsync(token);
            db.ChangeTracker.Clear();
            await db.Database.MigrateAsync("20261219103701_AdapterPing", token);
            Guid first = Guid.CreateVersion7();
            Guid second = Guid.CreateVersion7();
            DateTimeOffset historyStart = now.AddMinutes(1);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO resources.PublicTemplates
                    (Id, Name, CreatedAt, UpdatedAt, IsDefault, IsRetired, ShowLatency, ShowObservedAt, HistoryDays, HistorySince)
                VALUES ({first}, 'First', {now}, {now}, 0, 0, 0, 0, 3, {historyStart}),
                       ({second}, 'Second', {now}, {now}, 0, 1, 1, 1, 0, NULL);
                UPDATE resources.Devices SET PublicPolicyVersion = 'template-v1',
                    PublicTemplateId = CASE WHEN Id = {active.Id} THEN {first} WHEN Id = {retired.Id} THEN {second} ELSE {Guid.CreateVersion7()} END,
                    IsPublic = 1, PublicSince = {now} WHERE Id <> {hidden.Id};
                """, token);
            await db.Database.MigrateAsync(token);
            Device published = await db.Devices.SingleAsync(d => d.IsPublic, token);
            Assert.AreEqual(active.Id, published.Id);
            Assert.AreEqual(PublicationPolicy.BaselineVersion, published.PublicPolicyVersion);
            Assert.AreEqual(now, published.PublicSince);
            published.SetPublication(false, null, historyStart.AddMinutes(1));
            Assert.IsNull(published.PublicSince);
            Assert.AreEqual(3, await db.Devices.CountAsync(d => !d.IsPublic && d.PublicSince == null, token));
            Assert.AreEqual(1, await db.Database.SqlQueryRaw<int>("""
                SELECT CASE WHEN OBJECT_ID('resources.PublicTemplates') IS NULL AND
                COL_LENGTH('resources.Devices','PublicTemplateId') IS NULL THEN 1 ELSE 0 END AS [Value]
                """).SingleAsync(token));
        }, context.CancellationToken);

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
    public Task DeviceVisibilityRequiresValidPolicyAndPublicMembership() => WithHostAsync(async (host, token) =>
    {
        IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        Device device = new("Router", "router.example", false, DateTimeOffset.UtcNow);
        device.SetPublication(true, PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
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
            Assert.AreEqual(await published.DeviceAsync(device.Id, token),
                Assert.ContainsSingle(await published.LookupDevicesAsync([device.Id, Guid.CreateVersion7()], token)));
            secondary.SetPublication(false, null, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
            Assert.IsEmpty((await published.DevicesAsync(null, 1, secondary.Id, token)).Items);
            primary.SetPublication(false, null, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
            Assert.IsNull(await published.DeviceAsync(device.Id, token));
            Assert.IsEmpty(await published.LookupDevicesAsync([device.Id], token));
            Assert.IsEmpty((await published.DevicesAsync(null, 1, null, token)).Items);
            primary.SetPublication(true, PublicationPolicy.BaselineVersion, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(token);
        }
        Assert.IsNotNull(await published.DeviceAsync(device.Id, token));
        Assert.HasCount(1, (await published.DevicesAsync(null, 1, group.Id, token)).Items);
        Assert.IsNotNull(await published.GroupSummaryAsync(group.Id, token));
        Assert.HasCount(1, (await published.GroupsAsync(null, 1, token)).Items);
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
        {
            foreach (string invalid in new[] { "BASELINE-V1", "baseline-v1 ", "template-v1" })
            {
                await db.Database.ExecuteSqlAsync($"UPDATE [resources].[Devices] SET [PublicPolicyVersion] = {invalid} WHERE [Id] = {device.Id}", token);
                Assert.IsNull(await published.DeviceAsync(device.Id, token));
                Assert.IsEmpty((await published.DevicesAsync(null, 1, group.Id, token)).Items);
                Assert.AreEqual(0, (await published.GroupSummaryAsync(group.Id, token))?.DeviceCount);
                Assert.AreEqual(group.Id, (await published.GroupsAsync(null, 1, token)).Items.Single().Id);
            }
        }
    });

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
    public Task PublishingAndRevokingUpdatesTheDevicePeriod() => WithHostAsync(async (host, token) =>
    {
        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        PublicationSettingsManager manager = scope.ServiceProvider.GetRequiredService<PublicationSettingsManager>();
        IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
        Guid actor = Guid.CreateVersion7();
        Device device = new("Router", "router.example", false, DateTimeOffset.UtcNow);
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token)) { db.Devices.Add(device); await db.SaveChangesAsync(token); }
        DateTimeOffset before = DateTimeOffset.UtcNow.AddSeconds(-2);
        PublicationSaveResult baseline = await manager.SetAsync(PublicationResourceKind.Device, device.Id,
            new PublicationChange(true, PublicationPolicy.BaselineVersion, Convert.ToBase64String(device.Version)), actor, token);
        Assert.AreEqual(PublicationSaveStatus.Updated, baseline.Status);
        await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
        {
            Device saved = await db.Devices.SingleAsync(x => x.Id == device.Id, token);
            Assert.AreEqual(PublicationPolicy.BaselineVersion, saved.PublicPolicyVersion);
            Assert.IsNotNull(saved.PublicSince);
            Assert.IsGreaterThanOrEqualTo(before, saved.PublicSince.Value);
            Assert.AreNotEqual(Device.PendingPublicSince, saved.PublicSince.Value);
        }
        PublicationSaveResult revoked = await manager.SetAsync(PublicationResourceKind.Device, device.Id,
            new PublicationChange(false, null, baseline.Settings!.Version), actor, token);
        Assert.AreEqual(PublicationSaveStatus.Updated, revoked.Status);
        await using ResourcesDbContext verify = await contexts.CreateDbContextAsync(token);
        Assert.IsFalse((await verify.Devices.SingleAsync(x => x.Id == device.Id, token)).IsPublic);
    });

    private Task WithHostAsync(Func<IHost, CancellationToken, Task> test) =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            HostApplicationBuilder builder = Host.CreateApplicationBuilder();
            builder.Services.AddModuleSqlServer<ResourcesDbContext>(database.ConnectionString, "resources");
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddScoped<IOutboxHandler, TestEventOutboxHandler>();
            builder.Services.AddScoped<OutboxWriter>();
            builder.Services.AddScoped<Vigiloom.Infrastructure.Messaging.EventOutbox>();
            builder.Services.AddScoped<ResourceWork>();
            builder.Services.AddScoped<PublicationSettingsManager>();
            using IHost host = builder.Build();
            await using (ResourcesDbContext db = await host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>().CreateDbContextAsync(token)) await db.Database.MigrateAsync(token);
            DbContextOptions<SchedulingDbContext> options = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext db = new(options)) await db.Database.MigrateAsync(token);
            await test(host, token);
        }, context.CancellationToken);
}
