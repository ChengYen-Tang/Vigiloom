using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Vigiloom.HostMonitoring.Esxi;

namespace Vigiloom.HostMonitoring.Tests.Esxi;

[TestClass]
public sealed class TransportTests(TestContext context)
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task OnlyEsxiAcceptsSelfSignedCertificatesByDefault(bool expired)
    {
        CancellationToken token = context.CancellationToken;
        using RSA key = RSA.Create(2048);
        CertificateRequest request = new("CN=esxi.example.org", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        using X509Certificate2 generated = request.CreateSelfSigned(now.AddDays(-2), now.AddDays(expired ? -1 : 1));
        byte[] pfx = generated.Export(X509ContentType.Pfx);
        using X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
        CryptographicOperations.ZeroMemory(pfx);

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
        HostSession.RegisterClient(builder.Services, new ConfigurationBuilder().Build());
        await using WebApplication server = builder.Build();
        server.MapGet("/sdk", () => Results.Ok());
        server.MapGet("/redirect", () => Results.Redirect("/sdk"));
        await server.StartAsync(token);
        Uri endpoint = new(new Uri(server.Urls.Single()), "/sdk");
        IHttpClientFactory clients = server.Services.GetRequiredService<IHttpClientFactory>();
        using HttpClient esxi = clients.CreateClient(nameof(HostSession));
        using HttpResponseMessage result = await esxi.GetAsync(endpoint, token);
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        using HttpResponseMessage redirect = await esxi.GetAsync(new Uri(endpoint, "/redirect"), token);
        Assert.AreEqual(HttpStatusCode.Found, redirect.StatusCode);

        using HttpClient ordinary = clients.CreateClient("resources");
        await AssertRejectedAsync(ordinary);
        ServiceCollection strict = new();
        HostSession.RegisterClient(strict, new ConfigurationManager { ["Vigiloom:Esxi:VerifyCertificate"] = "true" });
        await using ServiceProvider provider = strict.BuildServiceProvider();
        using HttpClient verified = provider.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(HostSession));
        await AssertRejectedAsync(verified);

        async Task AssertRejectedAsync(HttpClient client)
        {
            HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            {
                using HttpResponseMessage response = await client.GetAsync(endpoint, token);
            });
            Assert.AreEqual(HttpRequestError.SecureConnectionError, error.HttpRequestError);
        }
    }
}
