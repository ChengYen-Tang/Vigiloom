using System.Text.Json.Serialization;

namespace Vigiloom.Contracts.Services;

public sealed record OtlpNetworks([property: JsonRequired] bool AllowAll, string[] Networks, string Version)
{
    public const string Path = "internal/v1/reception/networks";
}

public sealed record UpdateOtlpNetworks(OtlpNetworks Policy, Guid ActorId);
