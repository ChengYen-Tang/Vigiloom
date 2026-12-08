using Microsoft.EntityFrameworkCore;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Resources.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ResourcesDataMigrationTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task Copy_PreservesDevicesAndGroupMemberships() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (source, outerToken) =>
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (target, token) =>
        {
            DbContextOptions<ResourcesDbContext> sourceOptions = Options(source.ConnectionString);
            DbContextOptions<ResourcesDbContext> targetOptions = Options(target.ConnectionString);
            await using (ResourcesDbContext db = new(sourceOptions)) await db.Database.MigrateAsync(token);
            await using (ResourcesDbContext db = new(targetOptions)) await db.Database.MigrateAsync(token);
            DbContextOptions<ResourceDeploymentLinksDbContext> sourceLinksOptions = new DbContextOptionsBuilder<ResourceDeploymentLinksDbContext>().UseSqlServer(source.ConnectionString,
                sql => sql.MigrationsHistoryTable(ResourceDeploymentLinksDbContext.MigrationHistory, "resources")).Options;
            DbContextOptions<ResourceDeploymentLinksDbContext> newLinksOptions = new DbContextOptionsBuilder<ResourceDeploymentLinksDbContext>().UseSqlServer(target.ConnectionString,
                sql => sql.MigrationsHistoryTable(ResourceDeploymentLinksDbContext.MigrationHistory, "resources")).Options;
            await using (ResourceDeploymentLinksDbContext db = new(sourceLinksOptions)) await db.Database.MigrateAsync(token);
            await using (ResourceDeploymentLinksDbContext db = new(newLinksOptions)) await db.Database.MigrateAsync(token);
            DateTimeOffset now = DateTimeOffset.UtcNow;
            AgentPackage package = new()
            { Id = Guid.CreateVersion7(), Version = "1.2.3", RuntimeIdentifier = "win-x64",
                Sha256 = new string('a', 64), ManifestSha256 = new string('b', 64), Size = 1024 };
            PublicTemplate template = new("Default", true, true, now);
            template.SetDefault(true, now);
            Guid sourceId = Guid.CreateVersion7();
            ApplicationCandidate candidate = new(sourceId, "new-api", "Production", "New API", "", now);
            ApplicationService approved = new(sourceId, "order-api", "Production", "Orders", "", now);
            Device device = new("Server", "server.example", true, DateTimeOffset.UtcNow);
            device.SetTemplatePublication(template.Id, false, now);
            Group group = new("Servers", DateTimeOffset.UtcNow);
            Guid serviceId = Guid.CreateVersion7();
            await using (ResourcesDbContext db = new(sourceOptions))
            {
                db.PublicTemplates.Add(template);
                db.Devices.Add(device);
                db.Groups.Add(group);
                db.DeviceGroups.Add(new DeviceGroup(group.Id, device.Id));
                db.ServiceGroups.Add(new ServiceGroup(group.Id, serviceId));
                db.DeviceTargets.Add(new DeviceTarget(device.Id, "extra.example"));
                await db.SaveChangesAsync(token);
            }
            Guid instanceId = Guid.CreateVersion7();
            DeploymentLink link = new(device.Id, instanceId, Guid.CreateVersion7(), "Verified", now);
            DeploymentLink ended = new(device.Id, instanceId, Guid.CreateVersion7(), "Previous", now.AddMinutes(-1));
            ended.End(now.AddSeconds(-30));
            await using (ResourceDeploymentLinksDbContext db = new(sourceLinksOptions))
            { db.Links.AddRange(link, ended); await db.SaveChangesAsync(token); }
            RegisteredAgent agent = new() { Id = Guid.CreateVersion7(), DeviceId = device.Id, DeviceGeneration = 0, Verifier = new byte[32], CreatedAt = now };
            AgentEnrollment enrollment = new()
            { Id = Guid.CreateVersion7(), DeviceId = device.Id, DeviceGeneration = 0,
                Verifier = new byte[32], CreatedAt = now, ExpiresAt = now.AddMinutes(15), AgentId = agent.Id };
            Guid updateId = Guid.CreateVersion7();
            await using (ResourcesDbContext db = new(sourceOptions))
            {
                db.ApplicationCandidates.Add(candidate); db.ApplicationServices.Add(approved);
                db.AgentPackages.Add(package); db.Agents.Add(agent); db.AgentEnrollments.Add(enrollment);
                db.AgentVersionAssignments.Add(new AgentVersionAssignment
                    { AgentId = agent.Id, PackageId = package.Id, UpdateId = updateId, AssignedBy = Guid.CreateVersion7(), AssignedAt = now });
                db.AgentUpdateTargets.Add(new AgentUpdateTarget
                    { Id = updateId, AgentId = agent.Id, PackageId = package.Id, Version = package.Version,
                        RuntimeIdentifier = package.RuntimeIdentifier, ManifestSha256 = package.ManifestSha256, AssignedAt = now });
                await db.SaveChangesAsync(token);
                // Model the former schema/table ownership without restoring the retired projects.
                await db.Database.ExecuteSqlRawAsync("""
                    EXEC('CREATE SCHEMA publishing'); EXEC('CREATE SCHEMA service'); EXEC('CREATE SCHEMA agent');
                    EXEC sp_rename 'resources.PublicTemplates', 'Templates'; ALTER SCHEMA publishing TRANSFER resources.Templates;
                    EXEC sp_rename 'resources.ApplicationCandidates', 'Candidates'; ALTER SCHEMA service TRANSFER resources.Candidates;
                    EXEC sp_rename 'resources.ApplicationServices', 'Services'; ALTER SCHEMA service TRANSFER resources.Services;
                    EXEC sp_rename 'resources.AgentPackages', 'Packages'; ALTER SCHEMA agent TRANSFER resources.Packages;
                    ALTER SCHEMA agent TRANSFER resources.Agents;
                    EXEC sp_rename 'resources.AgentEnrollments', 'Enrollments'; ALTER SCHEMA agent TRANSFER resources.Enrollments;
                    EXEC sp_rename 'resources.AgentVersionAssignments', 'VersionAssignments'; ALTER SCHEMA agent TRANSFER resources.VersionAssignments;
                    EXEC sp_rename 'resources.AgentUpdateTargets', 'UpdateTargets'; ALTER SCHEMA agent TRANSFER resources.UpdateTargets;
                    """, token);
            }
            await ResourcesDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, token);
            await using (ResourceDeploymentLinksDbContext db = new(newLinksOptions))
            {
                Assert.IsTrue(await db.Links.AnyAsync(x => x.Id == link.Id && x.DeviceId == device.Id && x.ServiceInstanceId == instanceId && x.EndedAt == null, token));
                Assert.IsTrue(await db.Links.AnyAsync(x => x.Id == ended.Id && x.EndedAt != null, token));
            }
            await using (ResourcesDbContext db = new(targetOptions))
            {
                Assert.IsTrue(await db.Devices.AnyAsync(x => x.Id == device.Id && x.Address == "server.example", token));
                Assert.IsTrue(await db.DeviceTargets.AnyAsync(x => x.DeviceId == device.Id && x.Address == "extra.example", token));
                Assert.IsTrue(await db.PublicTemplates.AnyAsync(x => x.Id == template.Id && x.IsDefault && x.ShowLatency, token));
                Assert.IsTrue(await db.Devices.AnyAsync(x => x.Id == device.Id && x.PublicTemplateId == template.Id, token));
                Assert.IsTrue(await db.DeviceGroups.AnyAsync(x => x.DeviceId == device.Id && x.GroupId == group.Id, token));
                Assert.IsTrue(await db.ServiceGroups.AnyAsync(x => x.ServiceId == serviceId && x.GroupId == group.Id, token));
                Assert.IsTrue(await db.ApplicationCandidates.AnyAsync(x => x.Id == candidate.Id && x.SourceId == sourceId, token));
                Assert.IsTrue(await db.ApplicationServices.AnyAsync(x => x.Id == approved.Id && x.DisplayName == "Orders", token));
                Assert.IsTrue(await db.AgentPackages.AnyAsync(x => x.Id == package.Id && x.Version == package.Version && x.Sha256 == package.Sha256, token));
                Assert.IsTrue(await db.Agents.AnyAsync(x => x.Id == agent.Id && x.DeviceId == device.Id, token));
                Assert.IsTrue(await db.AgentEnrollments.AnyAsync(x => x.Id == enrollment.Id && x.AgentId == agent.Id, token));
                Assert.IsTrue(await db.AgentVersionAssignments.AnyAsync(x => x.AgentId == agent.Id && x.PackageId == package.Id && x.UpdateId == updateId, token));
                Assert.IsTrue(await db.AgentUpdateTargets.AnyAsync(x => x.Id == updateId && x.AgentId == agent.Id && x.PackageId == package.Id, token));
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => ResourcesDataMigration.CopyAsync(source.ConnectionString, target.ConnectionString, token));
        }, outerToken), TestContext.CancellationToken);

    private static DbContextOptions<ResourcesDbContext> Options(string connection) =>
        new DbContextOptionsBuilder<ResourcesDbContext>().UseSqlServer(connection,
            sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
}
