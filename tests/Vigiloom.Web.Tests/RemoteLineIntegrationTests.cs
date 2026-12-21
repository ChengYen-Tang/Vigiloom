extern alias OperationsHost;
using Vigiloom.Infrastructure.Clients.Platform;

using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using OperationsHost::Vigiloom.Operations.Application.Line;
using OperationsHost::Vigiloom.Operations.Persistence;
using Vigiloom.Testing.SqlServer;

namespace Vigiloom.Web.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class RemoteLineIntegrationTests(TestContext context)
{
    [TestMethod]
    public Task OperationsReceivesSignedWebhookAndStoresSettings() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            DbContextOptions<OperationsDbContext> operations = new DbContextOptionsBuilder<OperationsDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "operations")).Options;
            DbContextOptions<SchedulingDbContext> scheduling = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (OperationsDbContext db = new(operations)) await db.Database.MigrateAsync(token);
            await using (SchedulingDbContext db = new(scheduling)) await db.Database.MigrateAsync(token);
            using WebApplicationFactory<OperationsHost::Program> host = new WebApplicationFactory<OperationsHost::Program>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Hangfire:Enabled", "false");
                builder.UseSetting("Temporal:EnableOperationsWorker", "false");
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                { ["ConnectionStrings:Operations"] = database.ConnectionString }));
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IDataProtectionProvider>();
                    services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
                    foreach (ServiceDescriptor? item in services.Where(item => item.ImplementationType?.Name is "WorkDispatcher" or "LineAggregationWorker").ToArray()) services.Remove(item);
                });
            });
            using HttpClient client = host.CreateClient();
            RemoteLine remote = new(client);
            Assert.IsTrue(await remote.SaveAsync(new Vigiloom.Infrastructure.Clients.Platform.LineChannelUpdate(true, "token", "secret", 25), Guid.CreateVersion7(), token));
            byte[] payload = Encoding.UTF8.GetBytes("{\"destination\":\"Utest\",\"events\":[{\"type\":\"join\",\"source\":{\"type\":\"group\",\"groupId\":\"Cnew\"}}]}");
            using HttpRequestMessage request = new(HttpMethod.Post, "/api/v1/line/webhook");
            request.Content = new ByteArrayContent(payload);
            request.Headers.Add("x-line-signature", Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes("secret"), payload)));
            using HttpResponseMessage response = await client.SendAsync(request, token);
            Assert.AreEqual(System.Net.HttpStatusCode.OK, response.StatusCode);
            Vigiloom.Infrastructure.Clients.Platform.LineChannelView settings = await remote.GetAsync(token);
            Assert.AreEqual(25, settings.AggregationSeconds);
            Assert.AreEqual("Cnew", Assert.ContainsSingle(settings.Groups).ExternalId);
            Assert.IsFalse(settings.Groups[0].Approved);
        }, context.CancellationToken);
}
