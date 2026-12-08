using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Telemetry;

namespace Vigiloom.Observability.Authentication;

internal sealed class ServiceSourceCredentialHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, SourceCredentials sources, ReceptionRejectionDiagnostics diagnostics) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "VigiloomServiceSource";
    private const string VersionClaim = "vigiloom:source-version";

    internal static AuthenticatedSource? FromPrincipal(ClaimsPrincipal principal)
    {
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out Guid id)) return null;
        string? encoded = principal.FindFirstValue(VersionClaim);
        if (encoded is null) return null;
        Span<byte> bytes = stackalloc byte[8];
        return Convert.TryFromBase64String(encoded, bytes, out int written) && written == bytes.Length
            ? new(id, bytes.ToArray()) : null;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? header = Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        bool internalCheck = Request.Path.Equals("/internal/telemetry/source/identity", StringComparison.OrdinalIgnoreCase);
        if (!internalCheck && !Request.Path.StartsWithSegments("/api/v1/otlp") &&
            !Request.Path.Equals("/api/v1/service-discovery/observations", StringComparison.OrdinalIgnoreCase) &&
            !Request.Path.StartsWithSegments("/api/v1/health-reports"))
            return AuthenticateResult.NoResult();
        ReceptionIngress ingress = Request.Path.StartsWithSegments("/api/v1/otlp") ||
            (internalCheck && Request.Headers["X-Vigiloom-Telemetry-Ingress"] == "otlp")
            ? ReceptionIngress.Otlp : ReceptionIngress.Discovery;
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { diagnostics.Record(ReceptionRejectionKind.CredentialRejected, ingress); return AuthenticateResult.NoResult(); }
        AuthenticatedSource? source = await sources.AuthenticateVersionedAsync(header[prefix.Length..], Context.RequestAborted);
        if (source is null || source.Version.Length != 8) { diagnostics.Record(ReceptionRejectionKind.CredentialRejected, ingress); return AuthenticateResult.Fail("Invalid credential."); }
        ClaimsIdentity identity = new(
        [
            new Claim(ClaimTypes.NameIdentifier, source.SourceId.ToString("D")),
            new Claim(VersionClaim, Convert.ToBase64String(source.Version)),
            new Claim("vigiloom:principal-type", "service-source")
        ], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
