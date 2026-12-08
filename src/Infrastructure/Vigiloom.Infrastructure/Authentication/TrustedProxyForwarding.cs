using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;

namespace Vigiloom.Infrastructure.Authentication;

public static class TrustedProxyForwarding
{
    public static ForwardedHeadersOptions? Create(IConfiguration configuration)
    {
        string[] addresses = configuration.GetSection("Vigiloom:Gateway:TrustedProxies").Get<string[]>() ?? [];
        if (addresses.Length == 0) return null;
        ForwardedHeadersOptions options = new()
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost,
            ForwardLimit = 1
        };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (string? address in addresses) options.KnownProxies.Add(IPAddress.Parse(address));
        return options;
    }
}
