using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Operations;
using Vigiloom.Contracts.Resources;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Infrastructure.Scheduling.Outbox;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Resources.Application;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Resources.Tests;

[TestClass, TestCategory("Integration"), TestCategory("Database")]
public sealed class DeviceDeletionTests(TestContext context)
{
    [TestMethod]
    public Task DeletionKeepsAuditsAndSharedResourcesAndCommitsCleanupWithTheDevice() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<T> Options<T>(string schema, string history = "__EFMigrationsHistory") where T : DbContext =>
                new DbContextOptionsBuilder<T>().UseSqlServer(database.ConnectionString,
                    sql => sql.MigrationsHistoryTable(history, schema)).Options;
            PooledDbContextFactory<ResourcesDbContext> contexts = new(Options<ResourcesDbContext>("resources"));
            await using ResourcesDbContext db = await contexts.CreateDbContextAsync(token);
            await using ResourceDeploymentLinksDbContext links = new(Options<ResourceDeploymentLinksDbContext>(
                "resources", ResourceDeploymentLinksDbContext.MigrationHistory));
            await using SchedulingDbContext scheduling = new(Options<SchedulingDbContext>("scheduling"));
            await db.Database.MigrateAsync(token);
            await links.Database.MigrateAsync(token);
            await scheduling.Database.MigrateAsync(token);

            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid actor = Guid.CreateVersion7();
            Device device = new("Retired host", "example.test", true, now);
            Device sibling = new("Router", "router.test", false, now);
            Group group = new("Lab", now);
            device.Archive(now);
            db.AddRange(device, sibling, group, new DeviceTarget(device.Id, "backup.test"),
                new DeviceGroup(group.Id, device.Id), new DeviceGroup(group.Id, sibling.Id),
                new DeviceAudit(device.Id, actor, "created", now));
            RegisteredAgent agent = new() { Id = Guid.CreateVersion7(), DeviceId = device.Id, Verifier = new byte[32], CreatedAt = now };
            db.Agents.Add(agent);
            AgentPackage package = new() { Id = Guid.CreateVersion7(), Version = "1.0", RuntimeIdentifier = "win-x64",
                Sha256 = new string('a', 64), ManifestSha256 = new string('b', 64), Size = 1 };
            AgentUpdateTarget update = new() { Id = Guid.CreateVersion7(), AgentId = agent.Id, PackageId = package.Id,
                Version = package.Version, RuntimeIdentifier = package.RuntimeIdentifier, ManifestSha256 = package.ManifestSha256, AssignedAt = now };
            db.AddRange(package, update,
                new AgentVersionAssignment { AgentId = agent.Id, PackageId = package.Id, UpdateId = update.Id, AssignedBy = actor, AssignedAt = now },
                new AgentEnrollment { Id = Guid.CreateVersion7(), DeviceId = device.Id, AgentId = agent.Id, CreatedAt = now, ExpiresAt = now.AddMinutes(5), Verifier = new byte[32] });
            await db.SaveChangesAsync(token);
            links.Links.Add(new DeploymentLink(device.Id, Guid.CreateVersion7(), actor, "test deployment", now));
            await links.SaveChangesAsync(token);
            string version = Convert.ToBase64String(device.Version);
            DeviceDeletion Deletion(OutboxWriter writer) => new(contexts, new ResourceWork(new EventOutbox(writer)), TimeProvider.System);
            DeviceDeletion deletion = Deletion(new OutboxWriter([new TestTemporalOutboxHandler()]));
            Assert.AreEqual(DeviceResultStatus.Conflict, await deletion.DeleteAsync(device.Id, Convert.ToBase64String(new byte[8]), actor, token));
            await Assert.ThrowsAsync<ArgumentException>(() => Deletion(new OutboxWriter([])).DeleteAsync(device.Id, version, actor, token));
            Assert.IsTrue(await db.Agents.AnyAsync(x => x.Id == agent.Id, token));
            Assert.IsTrue(await links.Links.AnyAsync(x => x.DeviceId == device.Id, token));
            Assert.AreEqual(DeviceResultStatus.Success, await deletion.DeleteAsync(device.Id, version, actor, token));
            Assert.AreEqual(DeviceResultStatus.NotFound, await deletion.DeleteAsync(device.Id, version, actor, token));
            Assert.AreEqual(sibling.Id, await db.Devices.Select(x => x.Id).SingleAsync(token));
            Assert.AreEqual(sibling.Id, await db.DeviceGroups.Select(x => x.DeviceId).SingleAsync(token));
            Assert.IsFalse(await db.DeviceTargets.AnyAsync(token));
            Assert.IsFalse(await db.Agents.AnyAsync(token));
            Assert.IsFalse(await db.AgentEnrollments.AnyAsync(token));
            Assert.IsFalse(await db.AgentVersionAssignments.AnyAsync(token));
            Assert.IsFalse(await db.AgentUpdateTargets.AnyAsync(token));
            Assert.IsTrue(await db.AgentPackages.AnyAsync(row => row.Id == package.Id, token));
            Assert.IsFalse(await links.Links.AnyAsync(token));
            AuditFeedPage feed = await new DeviceAuditFeed(contexts).QueryAsync(new(now.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1)), token);
            Assert.AreSequenceEqual(new[] { AuditFeedAction.DeviceCreated, AuditFeedAction.DeviceDeleted }, feed.Items.Select(x => x.Action).ToArray(), SequenceOrder.InAnyOrder);
            Assert.IsTrue(feed.Items.All(x => x.SubjectId == device.Id && x.ActorId == actor));
            string payload = await db.Database.SqlQueryRaw<string>("SELECT Payload AS [Value] FROM scheduling.Outbox").SingleAsync(token);
            ServiceEvent envelope = JsonSerializer.Deserialize<ServiceEvent>(payload)!;
            Assert.AreEqual(nameof(DeviceDeleted), envelope.Kind);
            DeviceDeleted message = JsonSerializer.Deserialize<DeviceDeleted>(envelope.Payload)!;
            Assert.AreEqual(device.Id, message.DeviceId);
            Assert.AreEqual(agent.Id, Assert.ContainsSingle(message.AgentIds));
        }, context.CancellationToken);
}
