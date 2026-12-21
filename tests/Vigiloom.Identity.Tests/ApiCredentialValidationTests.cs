extern alias IdentityHost;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.Identity.Domain;
using Vigiloom.Identity.Persistence;
using Vigiloom.Testing.SqlServer;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Exports;

namespace Vigiloom.Identity.Tests;

[TestClass]
[TestCategory("Integration")]
[TestCategory("Database")]
public sealed class ApiCredentialValidationTests
{
    public TestContext TestContext { get; set; } = null!;

    [AssemblyCleanup]
    public static void CleanupAssembly() => SqlTestDatabase.CompleteRun();

    [TestMethod]
    public Task Validate_ReflectsCredentialRevocation() =>
        SqlTestDatabase.ExecuteAsync(TestDatabaseServer.FromEnvironment(), async (database, token) =>
        {
            using WebApplicationFactory<IdentityHost::Program> factory = new WebApplicationFactory<IdentityHost::Program>().WithWebHostBuilder(builder =>
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?> { ["ConnectionStrings:VigiloomIdentity"] = database.ConnectionString })));
            IDbContextFactory<IdentityAccessDbContext> contexts = factory.Services.GetRequiredService<IDbContextFactory<IdentityAccessDbContext>>();
            byte[] secret = RandomNumberGenerator.GetBytes(32);
            Account owner = new() { UserName = "owner", LockoutEnabled = true };
            Role admin = new(BuiltInRoles.Administrator);
            Role reader = new(BuiltInRoles.ReadOnly);
            ApiCredential credential = new("integration", SHA256.HashData(secret), true, DateTimeOffset.UtcNow.AddDays(1), owner.Id);
            byte[] verifier = SHA256.HashData([.. "MCP:"u8, .. secret]);
            ApiCredential mcp = new("mcp", verifier, false, DateTimeOffset.UtcNow.AddDays(1), owner.Id, TokenUse.Mcp);
            ApiCredential expired = new("expired", verifier, true, DateTimeOffset.UtcNow.AddDays(-1), owner.Id, TokenUse.Mcp);
            ApiCredential dual = new("combined", verifier, true, null, owner.Id, TokenUse.Both);
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync("20261221121339_PersonalAccessTokens", token);
                db.Users.Add(owner);
                db.Roles.AddRange(admin, reader);
                db.UserRoles.Add(new() { UserId = owner.Id, RoleId = admin.Id });
                db.ApiCredentials.AddRange(credential, mcp, expired);
                await db.SaveChangesAsync(token);
                await db.Database.MigrateAsync(token);
                Assert.AreEqual(credential.ExpiresAt, await db.ApiCredentials.Where(x => x.Id == credential.Id)
                    .Select(x => x.ExpiresAt).SingleAsync(token));
                db.ApiCredentials.Add(dual);
                await db.SaveChangesAsync(token);
            }
            string value = $"vlg_{credential.Id:D}.{WebEncoders.Base64UrlEncode(secret)}";
            using HttpClient client = factory.CreateClient();
            async Task AssertValidationAsync(string purpose, string prefix, Guid id, HttpStatusCode expected)
            {
                VerifyApiCredentialRequest request = new($"{prefix}_{id:D}.{WebEncoders.Base64UrlEncode(secret)}");
                using HttpResponseMessage result = await client.PostAsJsonAsync($"/internal/identity/{purpose}-credentials/validate", request, token);
                Assert.AreEqual(expected, result.StatusCode);
            }
            await AssertValidationAsync("mcp", "vlg", mcp.Id, HttpStatusCode.OK);
            await AssertValidationAsync("mcp", "vlg", expired.Id, HttpStatusCode.Unauthorized);
            await AssertValidationAsync("mcp", "vlg", credential.Id, HttpStatusCode.Unauthorized);
            await AssertValidationAsync("api", "vlg", mcp.Id, HttpStatusCode.Unauthorized);
            DateTimeOffset until = DateTimeOffset.UtcNow;
            ExportSelection export = new(ExportKind.Traces, Guid.CreateVersion7(), until.AddHours(-1), until);
            ExportGrant grant = new(mcp.McpActorId!.Value, new([export]));
            const string grants = "/internal/identity/mcp-exports/";
            using HttpResponseMessage download = await client.PostAsJsonAsync(grants + "issue", grant, token);
            ExportDownload ticket = (await download.Content.ReadFromJsonAsync<ExportDownload>(cancellationToken: token))!;
            using HttpResponseMessage redeemed = await client.PostAsJsonAsync(grants + "redeem", ticket.Body, token);
            ExportGrant resultGrant = (await redeemed.Content.ReadFromJsonAsync<ExportGrant>(cancellationToken: token))!;
            Assert.AreEqual(mcp.McpActorId, resultGrant.CredentialId);
            Assert.AreEqual(export, Assert.ContainsSingle(resultGrant.Selection.Files));
            using HttpResponseMessage tampered = await client.PostAsJsonAsync(grants + "redeem", new ExportTicket("invalid"), token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, tampered.StatusCode);
            using HttpResponseMessage wrong = await client.PostAsJsonAsync(grants + "issue", grant with { CredentialId = credential.Id }, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, wrong.StatusCode);
            using (HttpResponseMessage response = await client.PostAsJsonAsync("/internal/identity/api-credentials/validate", new VerifyApiCredentialRequest(value), token))
            {
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
                Assert.IsTrue(response.Headers.CacheControl?.NoStore ?? false);
                VerifiedApiCredentialResponse? result = await response.Content.ReadFromJsonAsync<VerifiedApiCredentialResponse>(cancellationToken: token);
                Assert.AreEqual(credential.Id, result!.Id);
                Assert.IsTrue(result.CanWrite);
            }
            using (HttpResponseMessage uppercase = await client.PostAsJsonAsync("/internal/identity/api-credentials/validate", new VerifyApiCredentialRequest("VLG_" + value[4..]), token))
                Assert.AreEqual(HttpStatusCode.OK, uppercase.StatusCode);
            await using (IdentityAccessDbContext db = await contexts.CreateDbContextAsync(token))
            {
                ApiCredential stored = await db.ApiCredentials.SingleAsync(x => x.Id == credential.Id, token);
                stored.Revoke(DateTimeOffset.UtcNow);
                (await db.ApiCredentials.SingleAsync(x => x.Id == mcp.Id, token)).Revoke(DateTimeOffset.UtcNow);
                await db.SaveChangesAsync(token);
            }
            async Task VerifyBothAsync(bool canWrite)
            {
                VerifyApiCredentialRequest request = new($"vlg_{dual.Id:D}.{WebEncoders.Base64UrlEncode(secret)}");
                foreach (string purpose in new[] { "api", "mcp" })
                {
                    using HttpResponseMessage response = await client.PostAsJsonAsync($"/internal/identity/{purpose}-credentials/validate", request, token);
                    VerifiedApiCredentialResponse access = (await response.Content.ReadFromJsonAsync<VerifiedApiCredentialResponse>(cancellationToken: token))!;
                    Assert.AreEqual(canWrite, access.CanWrite);
                    Assert.AreEqual(purpose == "api" ? dual.Id : dual.McpActorId!.Value, access.Id);
                }
            }
            await VerifyBothAsync(true);
            await using IdentityAccessDbContext changes = await contexts.CreateDbContextAsync(token);
            changes.UserRoles.Remove(await changes.UserRoles.SingleAsync(token));
            changes.UserRoles.Add(new() { UserId = owner.Id, RoleId = reader.Id });
            await changes.SaveChangesAsync(token);
            await VerifyBothAsync(false);
            using HttpResponseMessage revoked = await client.PostAsJsonAsync("/internal/identity/api-credentials/validate", new VerifyApiCredentialRequest(value), token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, revoked.StatusCode);
            await AssertValidationAsync("mcp", "vlg", mcp.Id, HttpStatusCode.Unauthorized);
            using HttpResponseMessage withdrawn = await client.PostAsJsonAsync(grants + "redeem", ticket.Body, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, withdrawn.StatusCode);
            using HttpResponseMessage issued = await client.PostAsJsonAsync(grants + "issue", grant with { CredentialId = dual.McpActorId!.Value }, token);
            ExportDownload dualTicket = (await issued.Content.ReadFromJsonAsync<ExportDownload>(cancellationToken: token))!;
            Account storedOwner = await changes.Users.SingleAsync(token);
            storedOwner.LockoutEnd = DateTimeOffset.UtcNow.AddHours(1);
            await changes.SaveChangesAsync(token);
            await AssertValidationAsync("api", "vlg", dual.Id, HttpStatusCode.Unauthorized);
            await AssertValidationAsync("mcp", "vlg", dual.Id, HttpStatusCode.Unauthorized);
            using HttpResponseMessage locked = await client.PostAsJsonAsync(grants + "redeem", dualTicket.Body, token);
            Assert.AreEqual(HttpStatusCode.Unauthorized, locked.StatusCode);
            changes.Users.Remove(storedOwner);
            await changes.SaveChangesAsync(token);
            await AssertValidationAsync("api", "vlg", dual.Id, HttpStatusCode.Unauthorized);
            await AssertValidationAsync("mcp", "vlg", dual.Id, HttpStatusCode.Unauthorized);
        }, TestContext.CancellationToken);
}
