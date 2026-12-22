using Vigiloom.Infrastructure.Clients.Applications;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Services;
using Vigiloom.Infrastructure.Authentication;
using Vigiloom.Web.Authentication;
using Vigiloom.Web.ServiceDetails;
using ServiceDetailsDto = Vigiloom.Contracts.Services.ServiceDetails;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class RemoteServiceHealthTests(TestContext context)
{
    [TestMethod]
    public async Task ReadsStatusAndHistoryFromObservationService()
    {
        Guid id = Guid.CreateVersion7();
        DateTimeOffset start = DateTimeOffset.UtcNow.AddHours(-1);
        DateTimeOffset end = DateTimeOffset.UtcNow;
        using HttpClient client = new(new Handler(id, start, end)) { BaseAddress = new Uri("http://observability/") };
        ServiceQueries? query = new(client);
        Assert.AreEqual(id, (await query.DetailAsync(id, context.CancellationToken))!.Id);
        Assert.IsEmpty((await query.InstancesAsync(id, 2, context.CancellationToken))!.Items);
        Assert.AreEqual(ServiceHealthState.Healthy, (await query.StatusAsync(id, context.CancellationToken))!.State);
        Assert.AreEqual(1.0, (await query.HistoryAsync(id, start, end, context.CancellationToken))!.Coverage);
        Assert.IsEmpty((await query.ObservationsAsync(id, 2, context.CancellationToken)).Items);
        Assert.AreEqual("available", (await query.MetricsAsync(id, context.CancellationToken)).State);
        Assert.AreEqual("available", (await query.MetricsAsync(id, start, end, context.CancellationToken)).State);
        Assert.IsEmpty((await query.LogsAsync(id, start, end, 2, "0123456789abcdef0123456789abcdef", context.CancellationToken)).Items);
        Assert.IsEmpty((await query.TracesAsync(id, start, end, 2, context.CancellationToken)).Items);
    }

    [TestMethod]
    public async Task ApplicationWorkspaceAuthorizesEachReadOnceAndStopsBeforeDownstreamQueriesWhenUnavailable()
    {
        Guid id = Guid.CreateVersion7();
        Guid missing = Guid.CreateVersion7();
        Guid account = Guid.CreateVersion7();
        DateTimeOffset now = DateTimeOffset.UtcNow;
        DateTimeOffset databaseTime = now.AddSeconds(-1);
        bool allowed = true;
        int validations = 0;
        using HttpClient identity = new(new ResponseHandler(request =>
        {
            Assert.AreEqual("/internal/identity/sessions/validate", request.RequestUri!.AbsolutePath);
            validations++;
            return allowed ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new ValidatedSessionResponse(account, "reader", ["Read only"])) }
                : new(HttpStatusCode.Unauthorized);
        })) { BaseAddress = new Uri("http://identity/") };
        List<string> calls = [];
        using HttpClient observability = new(new ResponseHandler(request =>
        {
            Uri uri = request.RequestUri!;
            string path = uri.AbsolutePath;
            calls.Add(path);
            object? value = path switch
            {
                string target when target == $"/internal/v1/services/{id:D}" => new ServiceDetailsDto(id, "API", "api", "", "prod", now, false, null, null, null, databaseTime),
                string target when target == $"/internal/v1/services/{id:D}/instances" => new ServiceInstancePage([], false),
                string target when target == $"/internal/v1/health/{id:D}/status" => new ServiceHealthStatus(ServiceHealthState.Healthy, 1, 0),
                string target when target == $"/internal/v1/health/{id:D}/history" => new ServiceHealthHistory([], 1, 1),
                string target when target == $"/internal/v1/services/{id:D}/http-metrics" => new ServiceHttpMetrics("available", null, null, null, null, null),
                string target when target == $"/internal/v1/services/{missing:D}" => null,
                _ => throw new InvalidOperationException($"Unexpected application request {path}.")
            };
            if (value is ServiceHealthHistory or ServiceHttpMetrics)
            {
                Assert.AreEqual(value is ServiceHealthHistory ? databaseTime.AddHours(-1) : databaseTime.AddMinutes(-30), DateTimeOffset.Parse(QueryHelpers.ParseQuery(uri.Query)["from"].ToString(), CultureInfo.InvariantCulture));
                Assert.AreEqual(databaseTime, DateTimeOffset.Parse(QueryHelpers.ParseQuery(uri.Query)["to"].ToString(), CultureInfo.InvariantCulture));
            }
            return value is null ? new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
        })) { BaseAddress = new Uri("http://observability/") };
        IdentityOptions options = new();
        ClaimsPrincipal user = new(new ClaimsIdentity([
            new Claim(options.ClaimsIdentity.UserIdClaimType, account.ToString("D")),
            new Claim(options.ClaimsIdentity.SecurityStampClaimType, "test-stamp"),
            new Claim(SessionLifetime.ExpirationClaim, now.AddHours(1).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture))
        ], "test"));
        await using ServiceProvider provider = new ServiceCollection()
            .AddSingleton(new RemoteWorkspaceIdentity(identity, Options.Create(options))).BuildServiceProvider();
        ApplicationWorkspaceReader reader = new(new ReaderState(user), new WorkspaceIdentityService(provider.GetRequiredService<IServiceScopeFactory>()),
            new ServiceQueries(observability), TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<ApplicationWorkspaceReader>.Instance);

        ApplicationWorkspaceData? result = await reader.ReadAsync(id, "instances", 2, null, null, context.CancellationToken);
        Assert.IsNotNull(result);
        Assert.AreEqual(id, result.Detail.Id);
        Assert.AreEqual(ServiceHealthState.Healthy, result.Health?.State);
        Assert.IsNotNull(result.Instances);
        Assert.AreEqual(1, validations);
        Assert.HasCount(3, calls);

        calls.Clear();
        Assert.IsNotNull(await reader.ReadAsync(id, "health", 1, null, null, context.CancellationToken));
        Assert.AreEqual(2, validations);
        Assert.HasCount(4, calls);

        calls.Clear();
        Assert.IsNull(await reader.ReadAsync(missing, "health", 1, null, null, context.CancellationToken));
        Assert.AreEqual(3, validations);
        Assert.AreSequenceEqual(new[] { $"/internal/v1/services/{missing:D}" }, calls);

        calls.Clear();
        allowed = false;
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => reader.ReadAsync(id, "instances", 2, null, null, context.CancellationToken));
        Assert.AreEqual(4, validations);
        Assert.IsEmpty(calls);
    }

    private sealed class ReaderState(ClaimsPrincipal user) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(user));
    }

    private sealed class ResponseHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(response(request));
    }

    private sealed class Handler(Guid id, DateTimeOffset start, DateTimeOffset end) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            object result;
            if (request.RequestUri!.AbsolutePath == $"/internal/v1/services/{id:D}")
                result = new Vigiloom.Contracts.Services.ServiceDetails(id, "API", "api", "", "prod", start, false, null, null, null, end);
            else if (request.RequestUri.AbsolutePath == $"/internal/v1/services/{id:D}/instances")
            {
                Assert.AreEqual("2", QueryHelpers.ParseQuery(request.RequestUri.Query)["page"].ToString());
                result = new ServiceInstancePage([], false);
            }
            else if (request.RequestUri.AbsolutePath == $"/internal/v1/services/{id:D}/health-observations")
            {
                Assert.AreEqual("2", QueryHelpers.ParseQuery(request.RequestUri.Query)["page"].ToString());
                result = new HealthObservationPage([], false);
            }
            else if (request.RequestUri.AbsolutePath == $"/internal/v1/services/{id:D}/http-metrics")
            {
                if (request.RequestUri.Query.Length > 0)
                {
                    Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query = QueryHelpers.ParseQuery(request.RequestUri.Query);
                    Assert.AreEqual(start, DateTimeOffset.Parse(query["from"].ToString()));
                    Assert.AreEqual(end, DateTimeOffset.Parse(query["to"].ToString()));
                }
                result = new ServiceHttpMetrics("available", null, null, null, null, null);
            }
            else if (request.RequestUri.AbsolutePath == $"/internal/v1/services/{id:D}/logs" || request.RequestUri.AbsolutePath == $"/internal/v1/services/{id:D}/traces")
            {
                Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query = QueryHelpers.ParseQuery(request.RequestUri.Query);
                Assert.AreEqual(start, DateTimeOffset.Parse(query["from"].ToString()));
                Assert.AreEqual(end, DateTimeOffset.Parse(query["to"].ToString()));
                Assert.AreEqual("2", query["page"].ToString());
                if (request.RequestUri.AbsolutePath.EndsWith("/logs", StringComparison.Ordinal))
                {
                    Assert.AreEqual("0123456789abcdef0123456789abcdef", query["traceId"].ToString());
                    result = new ServiceEvidencePage<ServiceLogEvidence>([], false, false);
                }
                else result = new ServiceEvidencePage<ServiceTraceEvidence>([], false, false);
            }
            else if (request.RequestUri.AbsolutePath == $"/internal/v1/health/{id:D}/status")
                result = new ServiceHealthStatus(ServiceHealthState.Healthy, 1, 0);
            else
            {
                Assert.AreEqual($"/internal/v1/health/{id:D}/history", request.RequestUri.AbsolutePath);
                Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query = QueryHelpers.ParseQuery(request.RequestUri.Query);
                Assert.AreEqual(start, DateTimeOffset.Parse(query["from"].ToString()));
                Assert.AreEqual(end, DateTimeOffset.Parse(query["to"].ToString()));
                result = new ServiceHealthHistory([], 1, 1);
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result) });
        }
    }
}
