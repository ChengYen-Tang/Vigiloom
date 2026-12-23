using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.WebUtilities;
using AngleSharp.Html.Parser;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Reflection;
using Vigiloom.Web.Components.Management;

namespace Vigiloom.Web.Tests;

[TestClass]
public sealed class LocalizationTests(TestContext context)
{
    [TestMethod]
    [DataRow("en", "Enter a value from 10 to 300.")]
    [DataRow("zh-TW", "請輸入 10 到 300 之間的數值。")]
    [DataRow("zh-Hans", "请输入 10 到 300 之间的数值。")]
    public void AgentSettingsRangeValidationUsesSelectedLanguage(string culture, string expected)
    {
        Type? form = typeof(AgentSettingsPage).GetNestedType("SettingsForm", BindingFlags.NonPublic)!;
        RangeAttribute range = form.GetProperty("HeartbeatSeconds")!.GetCustomAttribute<RangeAttribute>()!;
        CultureInfo previous = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            Assert.AreEqual(expected, range.FormatErrorMessage("HeartbeatSeconds"));
        }
        finally { CultureInfo.CurrentUICulture = previous; }
    }

    [TestMethod]
    [DataRow("en", "Overview", "Sign in")]
    [DataRow("zh-TW", "監控總覽", "登入")]
    [DataRow("zh-Hans", "监控总览", "登录")]
    public async Task PublicStatusPrerenderUsesSelectedLanguage(string culture, string title, string signIn)
    {
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Services:Identity:Url"] = "http://127.0.0.1:1",
                ["Services:Resources:Url"] = "http://127.0.0.1:1",
                ["Services:Network:Url"] = "http://127.0.0.1:1",
                ["Services:Observability:Url"] = "http://127.0.0.1:1",
                ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                ["Services:Security:Url"] = "http://127.0.0.1:1",
                ["Services:Operations:Url"] = "http://127.0.0.1:1",
                ["Hangfire:Enabled"] = "false"
            }));
        });
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(culture);
        using HttpResponseMessage response = await client.GetAsync("/", context.CancellationToken);
        response.EnsureSuccessStatusCode();
        AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(
            await response.Content.ReadAsStringAsync(context.CancellationToken), context.CancellationToken);
        Assert.AreEqual(title, document.QuerySelector("main h1")?.TextContent.Trim());
        Assert.AreEqual(signIn, document.QuerySelector("header a[href='/account/login?ReturnUrl=%2F']")?.TextContent.Trim());
        Assert.Contains(title, document.Title ?? "");
        AngleSharp.Dom.IElement? reconnect = document.QuerySelector("#components-reconnect-modal");
        Assert.IsNotNull(reconnect);
        Assert.Contains(culture switch
        {
            "en" => "Connection lost. Reconnecting",
            "zh-Hans" => "连接已中断，正在重新连接",
            _ => "連線已中斷，正在重新連線"
        }, reconnect.TextContent);
    }

    [TestMethod]
    [DataRow("en", "en")]
    [DataRow("zh-TW", "zh-TW")]
    [DataRow("zh-tw", "zh-TW")]
    [DataRow("zh-Hans", "zh-Hans")]
    [DataRow("fr", "zh-TW")]
    public async Task LoginPageUsesSupportedRequestCulture(string requested, string expected)
    {
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Services:Identity:Url"] = "http://127.0.0.1:1",
                ["Services:Resources:Url"] = "http://127.0.0.1:1",
                ["Services:Network:Url"] = "http://127.0.0.1:1",
                ["Services:Observability:Url"] = "http://127.0.0.1:1",
                ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                ["Services:Security:Url"] = "http://127.0.0.1:1",
                ["Services:Operations:Url"] = "http://127.0.0.1:1",
                ["Hangfire:Enabled"] = "false"
            }));
        });
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue(requested));
        using HttpResponseMessage response = await client.GetAsync("/account/login", context.CancellationToken);
        response.EnsureSuccessStatusCode();
        string html = await response.Content.ReadAsStringAsync(context.CancellationToken);
        Assert.Contains($"<html lang=\"{expected}\">", html);
        Assert.Contains("autostart=\"false\"", html);
        AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(html, context.CancellationToken);
        Assert.IsNotNull(document.QuerySelector("script[src^='start'][src$='.js']"));
        if (expected == "zh-TW") { Assert.IsNotNull(document.QuerySelector("summary[aria-label='語言']")); Assert.Contains("登入 Vigiloom", document.Body!.TextContent); }
        if (expected == "en") { Assert.IsNotNull(document.QuerySelector("summary[aria-label='Language']")); Assert.Contains("Sign in to Vigiloom", document.Body!.TextContent); }
        if (expected == "zh-Hans") { Assert.IsNotNull(document.QuerySelector("summary[aria-label='语言']")); Assert.Contains("登录 Vigiloom", document.Body!.TextContent); }
    }

    [TestMethod]
    [DataRow("en", "Enter your username.", "Enter your password.")]
    [DataRow("zh-TW", "請輸入帳號。", "請輸入密碼。")]
    [DataRow("zh-Hans", "请输入账号。", "请输入密码。")]
    public async Task LoginValidationUsesSelectedLanguage(string culture, string usernameMessage, string passwordMessage)
    {
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Services:Identity:Url"] = "http://127.0.0.1:1",
                ["Services:Resources:Url"] = "http://127.0.0.1:1",
                ["Services:Network:Url"] = "http://127.0.0.1:1",
                ["Services:Observability:Url"] = "http://127.0.0.1:1",
                ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                ["Services:Security:Url"] = "http://127.0.0.1:1",
                ["Services:Operations:Url"] = "http://127.0.0.1:1",
                ["Hangfire:Enabled"] = "false"
            }));
        });
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue(culture));
        using HttpResponseMessage page = await client.GetAsync("/account/login", context.CancellationToken);
        AngleSharp.Html.Dom.IHtmlDocument? document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(context.CancellationToken), context.CancellationToken);
        AngleSharp.Dom.IElement form = document.QuerySelector("form")!;
        Dictionary<string, string>? fields = form.QuerySelectorAll("input[type=hidden][name]").ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
        fields["Input.UserName"] = "";
        fields["Input.Password"] = "";
        using HttpResponseMessage result = await client.PostAsync("/account/login", new FormUrlEncodedContent(fields), context.CancellationToken);
        string body = (await new HtmlParser().ParseDocumentAsync(await result.Content.ReadAsStringAsync(context.CancellationToken), context.CancellationToken)).Body!.TextContent;
        Assert.Contains(usernameMessage, body);
        Assert.Contains(passwordMessage, body);
    }

    [TestMethod]
    public async Task LanguageChoicePersistsAndRejectsExternalRedirects()
    {
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Services:Identity:Url"] = "http://127.0.0.1:1",
                ["Services:Resources:Url"] = "http://127.0.0.1:1",
                ["Services:Network:Url"] = "http://127.0.0.1:1",
                ["Services:Observability:Url"] = "http://127.0.0.1:1",
                ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                ["Services:Security:Url"] = "http://127.0.0.1:1",
                ["Services:Operations:Url"] = "http://127.0.0.1:1",
                ["Hangfire:Enabled"] = "false"
            }));
        });
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        using HttpResponseMessage choice = await client.GetAsync("/culture/set?culture=en&returnUrl=%2Faccount%2Flogin", context.CancellationToken);
        Assert.AreEqual("/account/login", choice.Headers.Location?.OriginalString);
        using HttpResponseMessage page = await client.GetAsync("/account/login", context.CancellationToken);
        Assert.Contains("<html lang=\"en\">", await page.Content.ReadAsStringAsync(context.CancellationToken));
        using HttpResponseMessage missing = await client.GetAsync("/missing-page", context.CancellationToken);
        Assert.AreEqual(System.Net.HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("<h1>Page not found</h1>", await missing.Content.ReadAsStringAsync(context.CancellationToken));
        using HttpResponseMessage translated = await client.GetAsync("/not-found", context.CancellationToken);
        Assert.Contains("<h1>Page not found</h1>", await translated.Content.ReadAsStringAsync(context.CancellationToken));
        using HttpResponseMessage unsafeRedirect = await client.GetAsync("/culture/set?culture=zh-Hans&returnUrl=%2F%2Fevil.example", context.CancellationToken);
        Assert.AreEqual("/", unsafeRedirect.Headers.Location?.OriginalString);
        using HttpResponseMessage unsupported = await client.GetAsync("/culture/set?culture=fr", context.CancellationToken);
        Assert.AreEqual(System.Net.HttpStatusCode.BadRequest, unsupported.StatusCode);

        using HttpResponseMessage original = await client.GetAsync("/account/login?culture=zh-Hans&ui-culture=zh-Hans&ReturnUrl=%2Fworkspace", context.CancellationToken);
        AngleSharp.Html.Dom.IHtmlDocument document = await new HtmlParser().ParseDocumentAsync(await original.Content.ReadAsStringAsync(context.CancellationToken), context.CancellationToken);
        AngleSharp.Dom.IElement? menu = document.QuerySelector("nav[data-enhance-nav='false']");
        Assert.IsNotNull(menu);
        string english = menu.QuerySelector("a[lang='en']")!.GetAttribute("href")!;
        Dictionary<string, Microsoft.Extensions.Primitives.StringValues> query = QueryHelpers.ParseQuery(new Uri(new Uri("https://localhost"), english).Query);
        Assert.AreEqual("/account/login?ReturnUrl=%2Fworkspace", query["returnUrl"].ToString());
        Assert.IsNotNull(menu.QuerySelector("a[lang='zh-TW'][href^='/culture/set?culture=zh-TW&']"));
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        using HttpResponseMessage traditional = await client.GetAsync("/culture/set?culture=zh-tw", context.CancellationToken);
        Assert.Contains("c=zh-TW|uic=zh-TW", Uri.UnescapeDataString(traditional.Headers.GetValues("Set-Cookie").Single()));
        using HttpResponseMessage saved = await client.GetAsync("/account/login", context.CancellationToken);
        Assert.Contains("<html lang=\"zh-TW\">", await saved.Content.ReadAsStringAsync(context.CancellationToken));
    }

    [TestMethod]
    public async Task SetupPageUsesEnglishForFormAndValidation()
    {
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Services:Identity:Url"] = "http://127.0.0.1:1",
                ["Services:Resources:Url"] = "http://127.0.0.1:1",
                ["Services:Network:Url"] = "http://127.0.0.1:1",
                ["Services:Observability:Url"] = "http://127.0.0.1:1",
                ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                ["Services:Security:Url"] = "http://127.0.0.1:1",
                ["Services:Operations:Url"] = "http://127.0.0.1:1",
                ["Hangfire:Enabled"] = "false"
            }));
        });
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        using HttpResponseMessage page = await client.GetAsync("/account/setup", context.CancellationToken);
        AngleSharp.Html.Dom.IHtmlDocument? document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(context.CancellationToken), context.CancellationToken);
        Assert.Contains("Create an administrator", document.Body!.TextContent);
        Dictionary<string, string>? fields = document.QuerySelector("form")!.QuerySelectorAll("input[type=hidden][name]")
            .ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
        fields["Input.SetupToken"] = "";
        fields["Input.UserName"] = "";
        fields["Input.Password"] = "password";
        fields["Input.ConfirmPassword"] = "different";
        using HttpResponseMessage response = await client.PostAsync("/account/setup", new FormUrlEncodedContent(fields), context.CancellationToken);
        string text = (await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(context.CancellationToken), context.CancellationToken)).Body!.TextContent;
        Assert.Contains("Enter the setup key.", text);
        Assert.Contains("Enter your username.", text);
        Assert.Contains("Passwords do not match.", text);
    }

    [TestMethod]
    [DataRow("en", "Enter the one-time code.", "Passwords do not match.")]
    [DataRow("zh-TW", "請輸入一次性代碼。", "兩次密碼不一致。")]
    [DataRow("zh-Hans", "请输入一次性代码。", "两次密码不一致。")]
    public async Task ResetPasswordValidationUsesSelectedLanguage(string culture, string codeMessage, string mismatchMessage)
    {
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Services:Identity:Url"] = "http://127.0.0.1:1",
                ["Services:Resources:Url"] = "http://127.0.0.1:1",
                ["Services:Network:Url"] = "http://127.0.0.1:1",
                ["Services:Observability:Url"] = "http://127.0.0.1:1",
                ["Services:HostMonitoring:Url"] = "http://127.0.0.1:1",
                ["Services:Security:Url"] = "http://127.0.0.1:1",
                ["Services:Operations:Url"] = "http://127.0.0.1:1",
                ["Hangfire:Enabled"] = "false"
            }));
        });
        using HttpClient client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(culture);
        using HttpResponseMessage page = await client.GetAsync("/account/reset-password", context.CancellationToken);
        AngleSharp.Html.Dom.IHtmlDocument? document = await new HtmlParser().ParseDocumentAsync(await page.Content.ReadAsStringAsync(context.CancellationToken), context.CancellationToken);
        Dictionary<string, string>? fields = document.QuerySelector("form")!.QuerySelectorAll("input[type=hidden][name]")
            .ToDictionary(element => element.GetAttribute("name")!, element => element.GetAttribute("value") ?? "");
        fields["Input.UserName"] = "example";
        fields["Input.Code"] = "";
        fields["Input.Password"] = "password";
        fields["Input.ConfirmPassword"] = "different";
        using HttpResponseMessage response = await client.PostAsync("/account/reset-password", new FormUrlEncodedContent(fields), context.CancellationToken);
        string text = (await new HtmlParser().ParseDocumentAsync(await response.Content.ReadAsStringAsync(context.CancellationToken), context.CancellationToken)).Body!.TextContent;
        Assert.Contains(codeMessage, text);
        Assert.Contains(mismatchMessage, text);
    }
}
