using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Vigiloom.Contracts.Agent;

namespace Vigiloom.Infrastructure.Authentication;

/// <summary>Shares one authentication result across the Gateway to Host hop only.</summary>
public sealed class AgentForwarding(IDataProtectionProvider provider)
{
    public const string Header = "X-Vigiloom-Agent-Context";
    private readonly IDataProtector protector = provider.CreateProtector("Vigiloom.AgentForwarding.v1");

    public string Protect(HttpRequest request, RegisteredAgentIdentity identity) =>
        ForRequest(request).Protect(JsonSerializer.Serialize(identity), TimeSpan.FromSeconds(5));

    public RegisteredAgentIdentity? Read(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(Header, out Microsoft.Extensions.Primitives.StringValues values) ||
            values.Count != 1 || values[0] is not { Length: > 0 and <= 1024 } ticket) return null;
        try
        {
            return JsonSerializer.Deserialize<RegisteredAgentIdentity>(ForRequest(request).Unprotect(ticket));
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException)
        {
            // Older gateways or different key rings fall back to online authentication.
            return null;
        }
    }

    private ITimeLimitedDataProtector ForRequest(HttpRequest request)
    {
        string binding = $"{request.Method}\n{request.Path}{request.QueryString}\n{request.Headers.Authorization}";
        return protector.CreateProtector(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(binding))))
            .ToTimeLimitedDataProtector();
    }
}
