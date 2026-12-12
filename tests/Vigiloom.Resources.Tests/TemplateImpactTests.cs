using Microsoft.EntityFrameworkCore;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Resources.Application.Publishing;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Resources.Tests;

[TestClass]
[DoNotParallelize]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class TemplateImpactTests(TestContext context)
{
    [TestMethod]
    public Task Preview_CoversAllAssignmentsAndDetectsChangesOutsidePage() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            await using ResourcesDbContext db = new(new DbContextOptionsBuilder<ResourcesDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options);
            await db.Database.MigrateAsync(token);
            Guid templateId = Guid.CreateVersion7();
            byte[] version = [0, 0, 0, 0, 0, 0, 0, 1];
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Device[] devices = Enumerable.Range(0, 52).Select(i => new Device($"Device {i}", "127.0.0.1", false, now)).ToArray();
            foreach (Device device in devices) device.SetTemplatePublication(templateId, false, now);
            devices[0].SetPublication(false, null, now);
            db.Devices.AddRange(devices);
            await db.SaveChangesAsync(token);

            Contracts.Publishing.PublicationImpact first = await TemplateImpact.ReadAsync(db, templateId, version, 1, token);
            Contracts.Publishing.PublicationImpact second = await TemplateImpact.ReadAsync(db, templateId, version, 2, token);
            Assert.IsNotNull(first);
            Assert.IsNotNull(second);
            Assert.AreEqual(52, first.Count);
            Assert.AreEqual(51, first.PublicCount);
            Assert.HasCount(50, first.Items);
            Assert.HasCount(2, second.Items);
            Assert.AreEqual(first.Fingerprint, second.Fingerprint);

            devices[51].Rename("Changed on second page", now.AddSeconds(1));
            await db.SaveChangesAsync(token);
            Contracts.Publishing.PublicationImpact updated = await TemplateImpact.ReadAsync(db, templateId, version, 1, token);
            Assert.IsNotNull(updated);
            Assert.AreNotEqual(first.Fingerprint, updated.Fingerprint);
            Contracts.Publishing.PublicationImpact newVersion = await TemplateImpact.ReadAsync(db, templateId, [0, 0, 0, 0, 0, 0, 0, 2], 1, token);
            Assert.IsNotNull(newVersion);
            Assert.AreNotEqual(updated.Fingerprint, newVersion.Fingerprint);

            devices[51].Archive(now.AddSeconds(2));
            await db.SaveChangesAsync(token);
            Contracts.Publishing.PublicationImpact archived = await TemplateImpact.ReadAsync(db, templateId, version, 1, token);
            Assert.IsNotNull(archived);
            Assert.AreEqual(51, archived.Count);
            Assert.AreNotEqual(updated.Fingerprint, archived.Fingerprint);
            devices[51].Restore(now.AddSeconds(3));
            await db.SaveChangesAsync(token);
            Contracts.Publishing.PublicationImpact restored = await TemplateImpact.ReadAsync(db, templateId, version, 1, token);
            Assert.IsNotNull(restored);
            Assert.AreEqual(52, restored.Count);
            Assert.AreNotEqual(archived.Fingerprint, restored.Fingerprint);
            devices[51].SetTemplatePublication(Guid.CreateVersion7(), false, now.AddSeconds(4));
            await db.SaveChangesAsync(token);
            Contracts.Publishing.PublicationImpact reassigned = await TemplateImpact.ReadAsync(db, templateId, version, 1, token);
            Assert.IsNotNull(reassigned);
            Assert.AreEqual(51, reassigned.Count);
            Assert.AreNotEqual(restored.Fingerprint, reassigned.Fingerprint);
        }, context.CancellationToken);
}
