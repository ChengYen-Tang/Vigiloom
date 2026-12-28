using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Vigiloom.Contracts.Devices;
using Vigiloom.Infrastructure.Security;
using Vigiloom.Resources.Application;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.HostMonitoring.Tests.Esxi;

[TestClass]
public sealed class TargetTests(TestContext context)
{
    [TestMethod, TestCategory("Integration"), TestCategory("Database")]
    public Task CredentialsBelongToOneDeviceAndAddressAndOnlyActiveTargetsAreCollected() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<ResourcesDbContext> options = new DbContextOptionsBuilder<ResourcesDbContext>()
                .UseSqlServer(database.ConnectionString, sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "resources")).Options;
            PooledDbContextFactory<ResourcesDbContext> factory = new(options);
            await using ResourcesDbContext db = new(options);
            await db.Database.MigrateAsync(token);
            EphemeralDataProtectionProvider keys = new();
            DeviceManagement devices = new(factory, TimeProvider.System, protection: keys);
            EsxiCatalog source = new(factory);
            Guid actor = Guid.CreateVersion7();
            EsxiLogin login = new() { Username = "reader", Password = "private test string" };
            DeviceInput input = new("ESXi", "host.example.org", [], false, Esxi: login);
            Assert.AreEqual(DeviceResultStatus.Invalid, (await devices.CreateAsync(input with { DeepMonitoring = true }, actor, token)).Status);
            DeviceDetails device = (await devices.CreateAsync(input, actor, token)).Device!;
            Assert.IsTrue(device.IsEsxi);
            Assert.IsFalse(device.DeepMonitoring);
            Assert.IsTrue(await source.ExistsAsync(device.Id, token));
            Assert.IsNull(await new DeviceAgentSource(factory).GetAsync(device.Id, token));
            Assert.DoesNotContain(login.Password, JsonSerializer.Serialize(device));
            EsxiTarget target = (await source.ActiveEsxiAsync(null, token)).Single();
            Assert.IsEmpty(await source.ActiveEsxiAsync(target.DeviceId, token));
            Assert.IsTrue(await source.CurrentEsxiAsync(target.DeviceId, target.Version, token));
            Assert.DoesNotContain(login.Password, Encoding.UTF8.GetString(target.Credentials));
            Assert.AreEqual(login.Password, EsxiCredentials.Open(keys, target).Password);
            Assert.Throws<CryptographicException>(() => EsxiCredentials.Open(keys, target with { Address = "other.example.org" }));
            Assert.Throws<CryptographicException>(() => EsxiCredentials.Open(keys, target with { DeviceId = Guid.CreateVersion7() }));

            DeviceInput edit = input with { Esxi = null, Version = device.Version };
            Assert.AreEqual(DeviceResultStatus.Invalid,
                (await devices.UpdateAsync(device.Id, edit with { Address = "other.example.org" }, actor, token)).Status);
            DeviceDetails off = (await devices.UpdateAsync(device.Id, edit with { Enabled = false }, actor, token)).Device!;
            Assert.IsEmpty(await source.ActiveEsxiAsync(null, token));
            Assert.IsFalse(await source.CurrentEsxiAsync(target.DeviceId, target.Version, token));
            DeviceDetails enabled = (await devices.UpdateAsync(device.Id, edit with { Version = off.Version }, actor, token)).Device!;
            Assert.AreEqual(login.Password, EsxiCredentials.Open(keys, (await source.ActiveEsxiAsync(null, token)).Single()).Password);
            Assert.IsFalse(await source.CurrentEsxiAsync(target.DeviceId, target.Version, token));
            Assert.AreEqual(DeviceResultStatus.Success, (await devices.SetArchivedAsync(device.Id, true, enabled.Version, actor, token)).Status);
            Assert.IsEmpty(await source.ActiveEsxiAsync(null, token));
        }, context.CancellationToken);
}
