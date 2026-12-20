using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Devices;
using Vigiloom.Contracts.Agent;
using Vigiloom.Contracts.Groups;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Resources;
using Vigiloom.Contracts.Workspace;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Resources.Domain;
using Vigiloom.Resources.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Infrastructure.Scheduling.Persistence;
using Vigiloom.Resources.AgentPackages;
using Vigiloom.Resources.Application.AgentPackages;
using Vigiloom.Resources.Application.AgentIdentity;

namespace Vigiloom.Resources.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class InternalApiTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public Task ApplicationOverviewCanContinueAcrossOldAndNewPageSizes() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("ConnectionStrings:Resources", database.ConnectionString);
                builder.ConfigureTestServices(services => services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>());
            });
            IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid source = Guid.CreateVersion7();
            Group group = new("Applications", now);
            Group self = new("Self", now);
            Device hostDevice = new("QA host", "qa.test", true, now);
            ApplicationService selfService = new(source, "self", "prod", "Self", "", now);
            ApplicationService[] services = Enumerable.Range(0, 301).Select(index =>
                new ApplicationService(source, $"app-{index:D3}", "prod", $"Application {index:D3}", "", now)).ToArray();
            await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                db.Groups.AddRange(group, self);
                db.ApplicationServices.AddRange(services);
                db.ApplicationServices.Add(selfService);
                db.Devices.Add(hostDevice);
                db.ServiceGroups.AddRange(new ServiceGroup(group.Id, services[0].Id), new(self.Id, selfService.Id));
                await db.SaveChangesAsync(token);
            }

            using HttpClient client = host.CreateClient();
            using HttpResponseMessage lookup = await client.PostAsJsonAsync("/internal/v1/resource-names",
                new ResourceNameQuery([hostDevice.Id, selfService.Id], [services[0].Id]), token);
            lookup.EnsureSuccessStatusCode();
            ResourceNames? names = await lookup.Content.ReadFromJsonAsync<ResourceNames>(token);
            Assert.IsNotNull(names);
            Assert.HasCount(1, names.Devices);
            Assert.HasCount(1, names.Services);
            Assert.AreEqual("QA host", names.Find(hostDevice.Id, "device"));
            Assert.AreEqual("Application 000 · prod", names.Find(services[0].Id, "service"));

            ResourceNameQuery candidates = new([hostDevice.Id], [selfService.Id, services[0].Id, services[300].Id]);
            using HttpResponseMessage monitored = await client.PostAsJsonAsync("/internal/v1/resource-names/monitoring", candidates, token);
            monitored.EnsureSuccessStatusCode();
            ResourceNames? allNames = await monitored.Content.ReadFromJsonAsync<ResourceNames>(token);
            Assert.IsNotNull(allNames);
            Assert.AreEqual("QA host", allNames.Devices[hostDevice.Id]);
            Assert.AreEqual("Application 300", allNames.Services[services[300].Id]);
            Assert.IsFalse(allNames.Services.ContainsKey(selfService.Id));
            using HttpResponseMessage scoped = await client.PostAsJsonAsync($"/internal/v1/resource-names/monitoring?groupId={group.Id:D}", candidates, token);
            scoped.EnsureSuccessStatusCode();
            ResourceNames? groupNames = await scoped.Content.ReadFromJsonAsync<ResourceNames>(token);
            Assert.IsNotNull(groupNames);
            Assert.IsEmpty(groupNames.Devices);
            Assert.AreEqual(services[0].Id, Assert.ContainsSingle(groupNames.Services.Keys));
            Assert.IsNull(names.Find(selfService.Id, "device"));

            const string catalogue = "/internal/v1/group-management/services?ungrouped=false&excludeSelf=true";
            GroupServiceOverviewPage? first = await client.GetFromJsonAsync<GroupServiceOverviewPage>($"{catalogue}&overview=true&page=1", token);
            Assert.IsNotNull(first);
            Assert.HasCount(250, first.Items);
            Assert.IsNull(first.Total);
            Assert.IsTrue(first.HasNextPage());

            GroupServiceOverviewPage? legacy = await client.GetFromJsonAsync<GroupServiceOverviewPage>($"{catalogue}&page={first.NextPage()}", token);
            Assert.IsNotNull(legacy);
            Assert.HasCount(50, legacy.Items);
            Assert.AreEqual(301, legacy.Total);
            Assert.IsNull(legacy.HasMore);
            Assert.IsTrue(legacy.HasNextPage());

            GroupServiceOverviewPage? last = await client.GetFromJsonAsync<GroupServiceOverviewPage>(
                $"{catalogue}&overview=true&page={legacy.NextPage()}", token);
            Assert.IsNotNull(last);
            Assert.HasCount(1, last.Items);
            Assert.IsFalse(last.HasNextPage());
            Assert.AreSequenceEqual(services.Select(service => service.Id), first.Items.Concat(legacy.Items).Concat(last.Items).Select(service => service.Id));

            GroupServiceOverviewPage? members = await client.GetFromJsonAsync<GroupServiceOverviewPage>(
                $"{catalogue}&groupId={group.Id:D}&member=true&page=1&overview=true", token);
            Assert.IsNotNull(members);
            Assert.AreEqual(services[0].Id, Assert.ContainsSingle(members.Items).Id);
            Assert.IsTrue(members.Items[0].IsMember);
            GroupServiceOverviewPage? selfMembers = await client.GetFromJsonAsync<GroupServiceOverviewPage>(
                $"{catalogue}&groupId={self.Id:D}&member=true&page=1&overview=true", token);
            Assert.IsNotNull(selfMembers);
            Assert.AreEqual(selfService.Id, Assert.ContainsSingle(selfMembers.Items).Id);
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task MonitoringOverviewSelectsGroupAndCurrentAgentBinding() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("ConnectionStrings:Resources", database.ConnectionString);
                builder.ConfigureTestServices(services => services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>());
            });
            IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Device active = new("Active", "active.example", true, now);
            Device disabled = new("Disabled", "disabled.example", true, now);
            disabled.Update(disabled.Name, disabled.Address, disabled.DeepMonitoring, false, now);
            Device archived = new("Archived", "archived.example", false, now);
            archived.Archive(now);
            Device selfDevice = new("Self node", "self.example", false, now);
            Group group = new("Servers", now);
            Group self = new("Self", now);
            Guid currentAgent = Guid.CreateVersion7();
            await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                db.Devices.AddRange(active, disabled, archived, selfDevice);
                db.Groups.AddRange(group, self);
                db.DeviceGroups.AddRange(new DeviceGroup(group.Id, active.Id), new(group.Id, archived.Id), new(self.Id, selfDevice.Id));
                db.DeviceTargets.Add(new DeviceTarget(active.Id, "extra.example"));
                db.Agents.AddRange(
                    new RegisteredAgent { Id = currentAgent, DeviceId = active.Id, DeviceGeneration = 0, CreatedAt = now, Verifier = new byte[32] },
                    new RegisteredAgent { Id = Guid.CreateVersion7(), DeviceId = active.Id, DeviceGeneration = 0, CreatedAt = now, RevokedAt = now, Verifier = new byte[32] },
                    new RegisteredAgent { Id = Guid.CreateVersion7(), DeviceId = disabled.Id, DeviceGeneration = 1, CreatedAt = now, Verifier = new byte[32] });
                await db.SaveChangesAsync(token);
            }
            using HttpClient client = host.CreateClient();
            const string overview = "/internal/v1/device-management/overview";
            DeviceOverviewPage? all = await client.GetFromJsonAsync<DeviceOverviewPage>(overview + "?page=1&excludeSelf=true&summary=true", token);
            Assert.IsNotNull(all);
            Assert.IsFalse(all.HasNextPage());
            Assert.IsNull(all.Total);
            Assert.AreSequenceEqual(new[] { active.Id, disabled.Id }, all.Items.Select(item => item.Id));
            DeviceOverviewItem hiddenAgent = all.Items.Single(item => item.Id == disabled.Id);
            Assert.IsNotNull(hiddenAgent.Agent);
            Assert.IsFalse(hiddenAgent.Agent.Device.Eligible);
            Assert.IsNull(hiddenAgent.Agent.Registration);

            DeviceOverviewPage? selection = await client.GetFromJsonAsync<DeviceOverviewPage>($"{overview}/groups/{group.Id:D}?page=1&summary=true", token);
            Assert.IsNotNull(selection);
            DeviceOverviewItem shown = Assert.ContainsSingle(selection.Items);
            Assert.AreEqual(active.Id, shown.Id);
            Assert.AreSequenceEqual(active.Version, shown.Version);
            Assert.AreSequenceEqual(new[] { "extra.example" }, shown.AdditionalTargets);
            Assert.IsNotNull(shown.Agent?.Registration);
            Assert.IsTrue(shown.Agent.Device.Eligible);
            Assert.AreEqual(currentAgent, shown.Agent.Registration.Id);
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task PingEndpointsCanReturnOnlyTheRequestedDeviceOrVerificationStatus() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("ConnectionStrings:Resources", database.ConnectionString);
                builder.ConfigureTestServices(services => services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>());
            });
            IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Device active = new("Active", "active.example", true, now);
            Device other = new("Other", "other.example", true, now);
            Device disabled = new("Disabled", "disabled.example", true, now);
            disabled.Update(disabled.Name, disabled.Address, disabled.DeepMonitoring, false, now);
            Group group = new("Servers", now);
            await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                db.Devices.AddRange(active, other, disabled);
                db.Groups.Add(group);
                db.DeviceGroups.Add(new DeviceGroup(group.Id, active.Id));
                db.DeviceTargets.Add(new DeviceTarget(active.Id, "extra.example"));
                await db.SaveChangesAsync(token);
            }

            using HttpClient client = host.CreateClient();
            PingDeviceSnapshot[]? filtered = await client.GetFromJsonAsync<PingDeviceSnapshot[]>($"/internal/v1/ping-targets?deviceId={active.Id:D}", token);
            Assert.IsNotNull(filtered);
            PingDeviceSnapshot device = Assert.ContainsSingle(filtered);
            Assert.AreEqual(active.Id, device.Id);
            Assert.AreSequenceEqual(new[] { "active.example", "extra.example" }, device.Targets.ToArray());
            PingDeviceSnapshot[]? inactive = await client.GetFromJsonAsync<PingDeviceSnapshot[]>($"/internal/v1/ping-targets?deviceId={disabled.Id:D}", token);
            Assert.IsNotNull(inactive);
            Assert.IsEmpty(inactive);

            const string verify = "/internal/v1/ping-targets/verify";
            PingTargetVerification target = new(active.Id, active.Version, "extra.example");
            using HttpResponseMessage status = await client.PostAsJsonAsync(verify + "?statusOnly=true", target, token);
            Assert.AreEqual(HttpStatusCode.NoContent, status.StatusCode);
            using HttpResponseMessage stale = await client.PostAsJsonAsync(verify + "?statusOnly=true", target with { Version = new byte[8] }, token);
            Assert.AreEqual(HttpStatusCode.NotFound, stale.StatusCode);
            using HttpResponseMessage legacy = await client.PostAsJsonAsync(verify, target, token);
            Assert.AreEqual(HttpStatusCode.OK, legacy.StatusCode);
            DeviceMonitoringContext? monitoring = await legacy.Content.ReadFromJsonAsync<DeviceMonitoringContext>(cancellationToken: token);
            Assert.IsNotNull(monitoring);
            Assert.AreEqual(active.Name, monitoring.Name);
            Assert.AreEqual(group.Id, Assert.ContainsSingle(monitoring.Groups).Id);

            const string verifyBatch = "/internal/v1/ping-targets/verify-batch";
            PingTargetVerification[] checks = [
                new(disabled.Id, disabled.Version, disabled.Address),
                target,
                target with { Target = "removed.example" },
                new(other.Id, other.Version, other.Address)
            ];
            using HttpResponseMessage batch = await client.PostAsJsonAsync(verifyBatch, checks, token);
            Assert.AreEqual(HttpStatusCode.OK, batch.StatusCode);
            int[]? positions = await batch.Content.ReadFromJsonAsync<int[]>(cancellationToken: token);
            Assert.IsNotNull(positions);
            Assert.AreSequenceEqual(new[] { 1, 3 }, positions.Order());

            using HttpResponseMessage oversized = await client.PostAsJsonAsync(verifyBatch,
                Enumerable.Repeat(target, PingTargetVerification.MaximumBatchSize + 1).ToArray(), token);
            Assert.AreEqual(HttpStatusCode.BadRequest, oversized.StatusCode);
        }, TestContext.CancellationToken);

    [TestMethod]
    public Task PingCatalog_ChangesValidatorForAdditionalTargetsAndDeviceRemoval() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("ConnectionStrings:Resources", database.ConnectionString);
                builder.ConfigureTestServices(services => services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>());
            });
            IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
            Device device = new("Router", "router.example", false, DateTimeOffset.UtcNow);
            await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                db.Devices.Add(device);
                db.DeviceTargets.AddRange(new DeviceTarget(device.Id, device.Address), new DeviceTarget(device.Id, "extra.example"));
                await db.SaveChangesAsync(token);
            }

            using HttpClient client = host.CreateClient();
            using HttpResponseMessage first = await ReadAsync(null);
            Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
            Assert.IsNotNull(first.Headers.ETag);
            PingDeviceSnapshot[]? devices = await first.Content.ReadFromJsonAsync<PingDeviceSnapshot[]>(cancellationToken: token);
            Assert.IsNotNull(devices);
            PingDeviceSnapshot snapshot = Assert.ContainsSingle(devices);
            Assert.AreEqual(device.Id, snapshot.Id);
            Assert.AreSequenceEqual(device.Version, snapshot.Version);
            Assert.AreSequenceEqual(new[] { "router.example", "extra.example" }, snapshot.Targets);
            using HttpResponseMessage unchanged = await ReadAsync(first.Headers.ETag);
            Assert.AreEqual(HttpStatusCode.NotModified, unchanged.StatusCode);
            Assert.AreEqual(first.Headers.ETag, unchanged.Headers.ETag);
            Assert.IsEmpty(await unchanged.Content.ReadAsByteArrayAsync(token));

            // These table changes intentionally leave the device rowversion unchanged.
            await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
                await db.DeviceTargets.Where(item => item.DeviceId == device.Id && item.Address == "extra.example").ExecuteDeleteAsync(token);
            using HttpResponseMessage changed = await ReadAsync(first.Headers.ETag);
            Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode);
            Assert.IsNotNull(changed.Headers.ETag);
            Assert.AreNotEqual(first.Headers.ETag, changed.Headers.ETag);
            PingDeviceSnapshot[]? updated = await changed.Content.ReadFromJsonAsync<PingDeviceSnapshot[]>(cancellationToken: token);
            Assert.IsNotNull(updated);
            Assert.AreSequenceEqual(new[] { "router.example" }, Assert.ContainsSingle(updated).Targets);

            await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
            {
                await db.DeviceTargets.Where(item => item.DeviceId == device.Id).ExecuteDeleteAsync(token);
                await db.Devices.Where(item => item.Id == device.Id).ExecuteDeleteAsync(token);
            }
            using HttpResponseMessage removed = await ReadAsync(changed.Headers.ETag);
            Assert.AreEqual(HttpStatusCode.OK, removed.StatusCode);
            PingDeviceSnapshot[]? empty = await removed.Content.ReadFromJsonAsync<PingDeviceSnapshot[]>(cancellationToken: token);
            Assert.IsNotNull(empty);
            Assert.IsEmpty(empty);

            async Task<HttpResponseMessage> ReadAsync(EntityTagHeaderValue? revision)
            {
                using HttpRequestMessage request = new(HttpMethod.Get, "/internal/v1/ping-targets?conditional=true");
                if (revision is not null) request.Headers.IfNoneMatch.Add(revision);
                return await client.SendAsync(request, token);
            }
        }, TestContext.CancellationToken);

    [TestMethod]
    public async Task ReturnsEnabledTargetsAndCurrentAgentEligibility()
    {
        string? temporal = Environment.GetEnvironmentVariable("VIGILOOM_TEST_TEMPORAL");
        if (string.IsNullOrWhiteSpace(temporal)) Assert.Inconclusive("Set VIGILOOM_TEST_TEMPORAL for the Temporal integration test.");
        string suffix = Guid.CreateVersion7().ToString("N");
        string networkQueue = "vigiloom-test-network-" + suffix;
        string agentQueue = "vigiloom-test-agent-" + suffix;
        string auditQueue = "vigiloom-test-audit-" + suffix;
        string observabilityQueue = "vigiloom-test-observation-" + suffix;
        string packagePath = Path.Combine(AppContext.BaseDirectory, "vigiloom-resource-flow-" + suffix);
        byte[] packageBytes = Encoding.UTF8.GetBytes("agent package");
        string archiveHash = Convert.ToHexStringLower(SHA256.HashData(packageBytes));
        using HttpClient github = new(new ReleaseHandler(packageBytes, archiveHash)) { BaseAddress = new Uri("https://api.github.com/") };
        TestIdentityHandler? identityHandler = new();
        try
        {
        await SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using WebApplicationFactory<Program> host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("ConnectionStrings:Resources", database.ConnectionString);
                builder.UseSetting("Temporal:Address", temporal);
                builder.UseSetting("Work:NetworkQueue", networkQueue);
                builder.UseSetting("Work:AgentQueue", agentQueue);
                builder.UseSetting("Work:AuditQueue", auditQueue);
                builder.UseSetting("Work:ObservabilityQueue", observabilityQueue);
                builder.UseSetting("Vigiloom:AgentPackages:CachePath", packagePath);
                builder.ConfigureTestServices(services =>
                {
                    ServiceDescriptor? dispatcher = services.SingleOrDefault(item => item.ImplementationType?.Name == "WorkDispatcher");
                    if (dispatcher is not null) services.Remove(dispatcher);
                    services.RemoveAll<GitHubAgentReleases>();
                    services.AddSingleton(new GitHubAgentReleases(github));
                    services.AddSingleton<IHostAgentVersion>(new LegacyCpuHost());
                    services.RemoveAll<IApiCredentialValidation>();
                    services.AddSingleton<IApiCredentialValidation, TestCredentialValidation>();
                    services.AddHttpClient(nameof(IdentityCookieValidator)).ConfigurePrimaryHttpMessageHandler(() => identityHandler);
                });
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["ConnectionStrings:Resources"] = database.ConnectionString, ["Temporal:Address"] = temporal,
                        ["Work:NetworkQueue"] = networkQueue, ["Work:AgentQueue"] = agentQueue }));
            });
            DbContextOptions<SchedulingDbContext> schedulingOptions = new DbContextOptionsBuilder<SchedulingDbContext>().UseSqlServer(database.ConnectionString,
                sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", "scheduling")).Options;
            await using (SchedulingDbContext scheduling = new(schedulingOptions)) await scheduling.Database.MigrateAsync(token);
            IDbContextFactory<ResourcesDbContext> contexts = host.Services.GetRequiredService<IDbContextFactory<ResourcesDbContext>>();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            Device active = new("Active", "active.example", true, now);
            Device disabled = new("Disabled", "disabled.example", true, now);
            Group group = new("Servers", now);
            Group self = new("Self", now);
            Guid serviceId = Guid.CreateVersion7();
            disabled.Update("Disabled", "disabled.example", true, false, now);
            await using (ResourcesDbContext db = await contexts.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                db.Devices.AddRange(active, disabled);
                db.Groups.AddRange(group, self);
                db.DeviceGroups.Add(new DeviceGroup(group.Id, active.Id));
                db.ServiceGroups.Add(new ServiceGroup(group.Id, serviceId));
                db.DeviceTargets.Add(new DeviceTarget(active.Id, "extra.example"));
                await db.SaveChangesAsync(token);
            }

            using HttpClient client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            AgentPackagePage? packages = await client.GetFromJsonAsync<AgentPackagePage>("/internal/v1/agent-packages", token);
            Assert.IsNotNull(packages);
            Assert.IsEmpty(packages.Items);
            using (HttpResponseMessage badPage = await client.GetAsync("/internal/v1/agent-packages?page=0", token))
                Assert.AreEqual(HttpStatusCode.BadRequest, badPage.StatusCode);
            PingDeviceSnapshot[]? targets = await client.GetFromJsonAsync<PingDeviceSnapshot[]>("/internal/v1/ping-targets", token);
            Assert.IsNotNull(targets);
            Assert.HasCount(1, targets);
            Assert.AreEqual(active.Id, targets[0].Id);
            Assert.AreSequenceEqual(new[] { "active.example", "extra.example" }, targets[0].Targets.ToArray(), SequenceOrder.InAnyOrder);
            DeviceAgentState? activeAgent = await client.GetFromJsonAsync<DeviceAgentState>($"/internal/v1/devices/{active.Id:D}/agent", token);
            DeviceAgentState? disabledAgent = await client.GetFromJsonAsync<DeviceAgentState>($"/internal/v1/devices/{disabled.Id:D}/agent", token);
            Assert.IsTrue(activeAgent?.Eligible);
            Assert.IsFalse(disabledAgent?.Eligible);
            using HttpResponseMessage missing = await client.GetAsync($"/internal/v1/devices/{Guid.CreateVersion7():D}/agent", token);
            Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
            GroupMembers? members = await client.GetFromJsonAsync<GroupMembers>($"/internal/v1/groups/{group.Id:D}/members", token);
            Assert.IsNotNull(members);
            Assert.AreSequenceEqual(new[] { active.Id }, members.DeviceIds.ToArray(), SequenceOrder.InAnyOrder);
            Assert.AreSequenceEqual(new[] { serviceId }, members.ServiceIds.ToArray(), SequenceOrder.InAnyOrder);
            using HttpResponseMessage missingGroup = await client.GetAsync($"/internal/v1/groups/{Guid.CreateVersion7():D}/members", token);
            Assert.AreEqual(HttpStatusCode.NotFound, missingGroup.StatusCode);

            Guid actorId = Guid.CreateVersion7();
            using HttpResponseMessage issued = await client.PostAsJsonAsync($"/internal/v1/devices/{active.Id:D}/agent-enrollments", new AgentEnrollmentCommand(actorId), token);
            AgentEnrollmentIssue? enrollment = await issued.Content.ReadFromJsonAsync<AgentEnrollmentIssue>(cancellationToken: token);
            Assert.AreEqual(AgentRegistrationStatus.Success, enrollment?.Status);
            byte[] machineSecret = RandomNumberGenerator.GetBytes(32);
            using HttpResponseMessage redeemed = await client.PostAsJsonAsync("/internal/v1/agent-enrollments/redeem", new AgentRedeemCommand(enrollment!.Secret, SHA256.HashData(machineSecret)), token);
            AgentEnrollmentResult? registration = await redeemed.Content.ReadFromJsonAsync<AgentEnrollmentResult>(cancellationToken: token);
            Assert.AreEqual(AgentRegistrationStatus.Success, registration?.Status);
            Guid agentId = registration!.AgentId!.Value;
            DeviceAgentOwnership? owner = await client.GetFromJsonAsync<DeviceAgentOwnership>($"/internal/v1/devices/{active.Id:D}/agent-ownership", token);
            Assert.IsTrue(owner!.Device.Eligible);
            Assert.AreEqual(agentId, owner.Registration!.Id);
            Assert.IsNull(owner.Registration.RevokedAt);
            string credential = AgentCredentials.Encode("vla", agentId, machineSecret);
            using HttpResponseMessage authenticated = await client.PostAsJsonAsync("/internal/v1/agents/authenticate", new AgentCredentialCommand(credential), token);
            Assert.AreEqual(agentId, (await authenticated.Content.ReadFromJsonAsync<RegisteredAgentIdentity>(cancellationToken: token))?.AgentId);
            using HttpResponseMessage downloaded = await client.PostAsJsonAsync("/internal/v1/agent-packages/download", new { Version = "1.2.3", RuntimeIdentifier = "win-x64" }, token);
            Assert.AreEqual(HttpStatusCode.NoContent, downloaded.StatusCode);
            using HttpResponseMessage compatible = await client.PostAsJsonAsync("/internal/v1/agent-packages/download", new { Version = "1.2.3", RuntimeIdentifier = "win-x64-compat" }, token);
            Assert.AreEqual(HttpStatusCode.NoContent, compatible.StatusCode);
            AgentPackagePage catalog = (await client.GetFromJsonAsync<AgentPackagePage>("/internal/v1/agent-packages", token))!;
            Assert.HasCount(2, catalog.Items);
            AgentPackageView standard = catalog.Items.Single(item => item.RuntimeIdentifier == "win-x64");
            AgentPackageView package = catalog.Items.Single(item => item.RuntimeIdentifier == "win-x64-compat");
            using HttpResponseMessage rejected = await client.PutAsJsonAsync($"/internal/v1/agents/{agentId:D}/assignment", new AgentVersionAssignmentCommand(standard.Id, "", actorId), token);
            Assert.AreEqual(VersionAssignmentResult.Conflict, await rejected.Content.ReadFromJsonAsync<VersionAssignmentResult>(cancellationToken: token));
            using HttpResponseMessage assigned = await client.PutAsJsonAsync($"/internal/v1/agents/{agentId:D}/assignment", new AgentVersionAssignmentCommand(package.Id, "", actorId), token);
            Assert.AreEqual(VersionAssignmentResult.Saved, await assigned.Content.ReadFromJsonAsync<VersionAssignmentResult>(cancellationToken: token));
            AgentVersionTarget? target = await client.GetFromJsonAsync<AgentVersionTarget>($"/internal/v1/agents/{agentId:D}/target", token);
            Assert.IsNotNull(target);
            Assert.AreEqual("win-x64-compat", target.RuntimeIdentifier);
            using HttpResponseMessage manifest = await client.GetAsync($"/internal/v1/agents/{agentId:D}/update/targets/{target.ManifestSha256}.json", token);
            Assert.AreEqual(HttpStatusCode.OK, manifest.StatusCode);
            Assert.AreSequenceEqual(packageBytes, await client.GetByteArrayAsync($"/internal/v1/agents/{agentId:D}/update/packages/{archiveHash}", token));
            using HttpResponseMessage cancelled = await client.PutAsJsonAsync($"/internal/v1/agents/{agentId:D}/assignment", new AgentVersionAssignmentCommand(null, target.Revision, actorId), token);
            Assert.AreEqual(VersionAssignmentResult.Saved, await cancelled.Content.ReadFromJsonAsync<VersionAssignmentResult>(cancellationToken: token));
            RecordedAgentUpdateTarget? recorded = await client.GetFromJsonAsync<RecordedAgentUpdateTarget>($"/internal/v1/agents/{agentId:D}/update-targets/{target.UpdateId:D}", token);
            Assert.AreEqual(target.PackageId, recorded?.PackageId);
            using HttpResponseMessage noCurrent = await client.GetAsync($"/internal/v1/agents/{agentId:D}/target", token);
            Assert.AreEqual(HttpStatusCode.NoContent, noCurrent.StatusCode);
            using HttpResponseMessage revoked = await client.PostAsJsonAsync($"/internal/v1/agents/{agentId:D}/revoke", new AgentRevokeCommand(actorId), token);
            Assert.AreEqual(AgentRegistrationStatus.Success, await revoked.Content.ReadFromJsonAsync<AgentRegistrationStatus>(cancellationToken: token));
            DeviceAgentOwnership? revokedOwner = await client.GetFromJsonAsync<DeviceAgentOwnership>($"/internal/v1/devices/{active.Id:D}/agent-ownership", token);
            Assert.AreEqual(agentId, revokedOwner!.Registration!.Id);
            Assert.IsNotNull(revokedOwner.Registration.RevokedAt);
            using HttpResponseMessage afterRevocation = await client.GetAsync($"/internal/v1/agents/{agentId:D}/update/packages/{archiveHash}", token);
            Assert.AreEqual(HttpStatusCode.NotFound, afterRevocation.StatusCode);

            using (HttpResponseMessage anonymous = await client.GetAsync("/api/v1/devices/", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            using (HttpResponseMessage anonymousPackages = await client.GetAsync("/api/v1/agent-packages", token)) Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousPackages.StatusCode);
            CookieAuthenticationOptions cookieOptions = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(IdentityConstants.ApplicationScheme);
            IdentityOptions identityOptions = host.Services.GetRequiredService<IOptions<IdentityOptions>>().Value;
            Claim[] claims = [ new Claim(identityOptions.ClaimsIdentity.UserIdClaimType, Guid.CreateVersion7().ToString("D")),
                new Claim(identityOptions.ClaimsIdentity.SecurityStampClaimType, "test-stamp") ];
            AuthenticationTicket ticket = new(new ClaimsPrincipal(new ClaimsIdentity(claims, IdentityConstants.ApplicationScheme)),
                new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(5) }, IdentityConstants.ApplicationScheme);
            using (HttpClient cookieClient = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), HandleCookies = false }))
            {
                cookieClient.DefaultRequestHeaders.Add("Cookie", $"{cookieOptions.Cookie.Name}={cookieOptions.TicketDataFormat.Protect(ticket)}");
                using HttpResponseMessage readerCookie = await cookieClient.GetAsync("/api/v1/devices/", token);
                Assert.AreEqual(HttpStatusCode.OK, readerCookie.StatusCode);
                using HttpResponseMessage deniedAgentManagement = await cookieClient.GetAsync($"/api/v1/agent-management/devices/{active.Id:D}", token);
                Assert.AreEqual(HttpStatusCode.Forbidden, deniedAgentManagement.StatusCode);
                using HttpResponseMessage removedTemplates = await cookieClient.GetAsync("/api/v1/admin/publications/templates", token);
                Assert.AreEqual(HttpStatusCode.NotFound, removedTemplates.StatusCode);
                using HttpResponseMessage deniedPublication = await cookieClient.GetAsync($"/api/v1/admin/publications/devices/{active.Id:D}", token);
                Assert.AreEqual(HttpStatusCode.Forbidden, deniedPublication.StatusCode);
                identityHandler.Revoked = true;
                using HttpResponseMessage revokedCookie = await cookieClient.GetAsync("/api/v1/devices/", token);
                Assert.AreEqual(HttpStatusCode.Unauthorized, revokedCookie.StatusCode);
            }
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_read");
            using (HttpResponseMessage readerPackages = await client.GetAsync("/api/v1/agent-packages", token)) Assert.AreEqual(HttpStatusCode.OK, readerPackages.StatusCode);
            using (HttpResponseMessage readerList = await client.GetAsync("/api/v1/devices/", token)) Assert.AreEqual(HttpStatusCode.OK, readerList.StatusCode);
            using (HttpResponseMessage reader = await client.PostAsJsonAsync("/api/v1/devices/", new DeviceInput("Denied", "denied.example", [], true), token))
                Assert.AreEqual(HttpStatusCode.Forbidden, reader.StatusCode);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "vlg_write");
            using (HttpRequestMessage deleteSelf = new(HttpMethod.Delete, $"/api/v1/groups/{self.Id:D}")
            {
                Content = JsonContent.Create(new Vigiloom.Contracts.Groups.GroupVersionRequest(Convert.ToBase64String(self.Version)))
            })
            using (HttpResponseMessage refused = await client.SendAsync(deleteSelf, token))
            {
                Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);
                Assert.Contains("protected_group", await refused.Content.ReadAsStringAsync(token));
            }
            using HttpResponseMessage create = await client.PostAsJsonAsync("/api/v1/devices/",
                new DeviceInput("Managed", "managed.example", [], true), token);
            Assert.AreEqual(HttpStatusCode.Created, create.StatusCode);
            DeviceDetails? created = await create.Content.ReadFromJsonAsync<DeviceDetails>(cancellationToken: token);
            Assert.IsNotNull(created);
            using HttpResponseMessage update = await client.PutAsJsonAsync($"/api/v1/devices/{created.Id:D}",
                new DeviceInput("Managed", "changed.example", [], true, Version: created.Version), token);
            Assert.AreEqual(HttpStatusCode.OK, update.StatusCode);
            DeviceDetails? updated = await update.Content.ReadFromJsonAsync<DeviceDetails>(cancellationToken: token);
            Assert.IsNotNull(updated);
            Assert.AreEqual("changed.example", updated.Address);
            using HttpResponseMessage archive = await client.PostAsJsonAsync($"/api/v1/devices/{created.Id:D}/archive",
                new DeviceVersionRequest(updated.Version), token);
            Assert.AreEqual(HttpStatusCode.OK, archive.StatusCode);
            DeviceDetails? archived = await archive.Content.ReadFromJsonAsync<DeviceDetails>(cancellationToken: token);
            Assert.IsNotNull(archived);
            Assert.IsTrue(archived.Archived);
            DeviceAgentState? archivedAgent = await client.GetFromJsonAsync<DeviceAgentState>($"/internal/v1/devices/{created.Id:D}/agent", token);
            Assert.IsFalse(archivedAgent?.Eligible);
            Assert.AreEqual(1L, archivedAgent?.Generation);
        }, TestContext.CancellationToken);
        }
        finally
        {
            if (Directory.Exists(packagePath)) Directory.Delete(packagePath, recursive: true);
        }
    }

    [AssemblyCleanup]
    public static void Cleanup() => SqlTestDatabase.CompleteRun();

    private sealed class TestCredentialValidation : IApiCredentialValidation
    {
        public Task<VerifiedApiCredentialResponse?> VerifyAsync(string value, CancellationToken token) =>
            Task.FromResult(value is "read" or "write" ? new VerifiedApiCredentialResponse(Guid.CreateVersion7(), value, value == "write") : null);
    }

    private sealed class LegacyCpuHost : IHostAgentVersion
    {
        public Task<AgentVersionObservation?> GetAsync(Guid agentId, CancellationToken token) =>
            Task.FromResult<AgentVersionObservation?>(new("1.0.0", "win-x64-compat", DateTimeOffset.UtcNow, null)
                { CpuFeatures = AgentCpuFeatures.Standard & ~AgentCpuFeatures.Popcnt });
    }

    private sealed class ReleaseHandler(byte[] archive, string hash) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.Host == "api.github.com")
            {
                string json = $$"""
                    {"tag_name":"agent-v1.2.3","assets":[
                        {"name":"agent-win-x64.zip","size":{{archive.Length}},"digest":"sha256:{{hash}}"},
                        {"name":"agent-win-x64-compat.zip","size":{{archive.Length}},"digest":"sha256:{{hash}}"}]}
                    """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) });
        }
    }

    private sealed class TestIdentityHandler : HttpMessageHandler
    {
        public bool Revoked { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (Revoked) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            IdentityClaim role = new(ClaimTypes.Role, WorkspaceAccess.ReadOnly, ClaimValueTypes.String, "LOCAL AUTHORITY", "LOCAL AUTHORITY");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ValidatedCookieResponse([role])) });
        }
    }
}
