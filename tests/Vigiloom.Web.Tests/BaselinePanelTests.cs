using Vigiloom.Infrastructure.Clients.Security;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vigiloom.Contracts.Agent.Baseline;
using Vigiloom.Contracts.Intelligence;
using Vigiloom.Web.Components.Devices;
using Vigiloom.Web.HostMonitoring;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class BaselinePanelTests
{
    [TestMethod]
    public async Task UnavailableSecurityServiceShowsErrorInsteadOfBreakingPage()
    {
        ServiceCollection services = new();
        services.AddLogging(); services.AddLocalization();
        services.AddSingleton(new Vigiloom.Web.Client.Services.BrowserTime(TimeZoneInfo.Utc));
        services.AddSingleton<NavigationManager, BaselineNavigation>();
        services.AddHttpClient("security", client => client.BaseAddress = new Uri("http://security/"))
            .ConfigurePrimaryHttpMessageHandler(() => new UnavailableHandler());
        services.AddScoped<BaselineAccess>();
        await using ServiceProvider provider = services.BuildServiceProvider();
        await using HtmlRenderer renderer = new(provider, provider.GetRequiredService<ILoggerFactory>());
        string html = await renderer.Dispatcher.InvokeAsync(async () =>
            (await renderer.RenderComponentAsync<BaselinePanel>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["DeviceId"] = Guid.CreateVersion7() }))).ToHtmlString());
        Assert.Contains("role=\"alert\"", html);
    }

    [TestMethod]
    [DataRow("en", "Security configuration baseline", "Password file permissions")]
    [DataRow("zh-Hans", "安全设置基准", "密码文件权限")]
    [DataRow("zh-TW", "安全設定基準", "密碼檔案權限")]
    public async Task ShowsLocalizedPrivateEvidence(string culture, string title, string checkTitle)
    {
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Guid device = Guid.CreateVersion7(); Guid revision = Guid.CreateVersion7(); DateTimeOffset now = DateTimeOffset.UtcNow;
            Guid source = Guid.CreateVersion7();
            BaselineCheckView check = new(BaselineSources.LinuxShadow, BaselineSources.LinuxShadowCheck, "check",
                BaselineSourceAvailability.Ready, "version", new BaselineEvidence(revision, now, "linux", BaselineOutcome.Fail, "test evidence", true),
                SourceId: source, ActiveRevisionId: revision,
                Notes: [new(source, revision, BaselineSources.LinuxShadowCheck, "Temporary maintenance", Guid.CreateVersion7(), now)]);
            DeviceBaselineView view = new(device, Guid.CreateVersion7(), 300, [check]);
            ServiceCollection services = new();
            services.AddLogging(); services.AddLocalization();
            services.AddSingleton(new Vigiloom.Web.Client.Services.BrowserTime(TimeZoneInfo.Utc));
            services.AddSingleton<NavigationManager, BaselineNavigation>();
            services.AddAuthorizationCore(options => options.AddPolicy("Administrator", policy => policy.RequireRole("Administrator")));
            services.AddCascadingAuthenticationState();
            services.AddSingleton<AuthenticationStateProvider, ReaderState>();
            services.AddHttpClient("security", client => client.BaseAddress = new Uri("https://security.invalid/"))
                .ConfigurePrimaryHttpMessageHandler(() => new ResponseHandler(view));
            services.AddScoped<BaselineAccess>();
            await using ServiceProvider provider = services.BuildServiceProvider();
            await using HtmlRenderer renderer = new(provider, provider.GetRequiredService<ILoggerFactory>());
            string? html = await renderer.Dispatcher.InvokeAsync(async () =>
                (await renderer.RenderComponentAsync<BaselinePanel>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["DeviceId"] = device }))).ToHtmlString());
            html = WebUtility.HtmlDecode(html);
            Assert.Contains(title, html); Assert.Contains(checkTitle, html); Assert.Contains("test evidence", html); Assert.Contains("Temporary maintenance", html);
            Assert.DoesNotContain("baseline-exception", html);
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    private sealed class BaselineNavigation : NavigationManager
    {
        public BaselineNavigation() => Initialize("https://vigiloom.invalid/", "https://vigiloom.invalid/devices");
    }

    private sealed class ReaderState : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "ReadOnly")], "test"))));
    }
    private sealed class ResponseHandler(DeviceBaselineView view) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(view) });
    }
    private sealed class UnavailableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }
}
