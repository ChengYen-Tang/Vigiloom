using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Vigiloom.Capacity;

internal static class ProbeServer
{
    internal static string Address(IServiceProvider services)
    {
        string address = services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        Uri endpoint = new(address);
        if (!endpoint.IsLoopback || endpoint.Port <= 0)
            throw new InvalidOperationException("Expected an isolated loopback listener.");
        return address;
    }

    internal static HttpClient Client<T>(WebApplicationFactory<T> factory) where T : class =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(Address(factory.Services)), AllowAutoRedirect = false, HandleCookies = false
        });

    internal static WebApplicationFactory<T> Start<T>(Dictionary<string, string?> settings, DateTimeOffset? sampleTime = null,
        IDataProtectionProvider? keys = null, IStartupFilter? filter = null) where T : class
    {
        string name = typeof(T).Assembly.GetName().Name!;
        string root = Path.GetFullPath(Path.Combine("src", "Hosts", name));
        if (!File.Exists(Path.Combine(root, $"{name}.csproj")))
            throw new InvalidOperationException("Run the capacity probe from the repository root.");
        Environment.SetEnvironmentVariable("ASPNETCORE_TEST_CONTENTROOT_" + name.Replace('.', '_').ToUpperInvariant(), root);
        WebApplicationFactory<T> host = new ProbeHost<T>(settings, sampleTime, keys, filter);
        host.UseKestrel(0);
        return host;
    }

    private sealed class MeasurementClock(DateTimeOffset sampleTime) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => sampleTime;
    }

    private sealed class ProbeHost<T>(Dictionary<string, string?> settings, DateTimeOffset? sampleTime, IDataProtectionProvider? keys,
        IStartupFilter? filter)
        : WebApplicationFactory<T> where T : class
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseUrls("http://127.0.0.1:0").UseSetting("Hangfire:Enabled", "false")
                .UseSetting("Vigiloom:SelfTelemetry:Enabled", "false").UseSetting("Vigiloom:Gateway:AutoCertificate", "false");
            builder.ConfigureLogging(logging => logging.ClearProviders());
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.Sources.Clear();
                config.AddInMemoryCollection(settings);
            });
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                if (filter is not null) services.AddSingleton(filter);
                if (sampleTime.HasValue) services.AddSingleton<TimeProvider>(new MeasurementClock(sampleTime.Value));
                services.RemoveAll<IDataProtectionProvider>();
                services.AddSingleton<IDataProtectionProvider>(keys ?? new EphemeralDataProtectionProvider());
            });
        }
    }
}
