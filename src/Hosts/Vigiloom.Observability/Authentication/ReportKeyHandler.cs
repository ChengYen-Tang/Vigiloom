using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Telemetry;

namespace Vigiloom.Observability.Authentication;

internal sealed class ReportKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, ReportCredentials credentials, ReceptionRejectionDiagnostics diagnostics) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "VigiloomReportKey";
    internal static Guid? FromPrincipal(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out Guid id) ? id : null;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? header = Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        bool internalCheck = Request.Path.Equals("/internal/telemetry/report-key/identity", StringComparison.OrdinalIgnoreCase);
        if (!internalCheck &&
            !Request.Path.Equals("/api/v1/service-discovery/observations", StringComparison.OrdinalIgnoreCase) &&
            !Request.Path.StartsWithSegments("/api/v1/health-reports"))
            return AuthenticateResult.NoResult();
        const ReceptionIngress ingress = ReceptionIngress.Discovery;
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { diagnostics.Record(ReceptionRejectionKind.CredentialRejected, ingress); return AuthenticateResult.NoResult(); }
        Guid? key = await credentials.AuthenticateAsync(header[prefix.Length..], Context.RequestAborted);
        if (key is null) { diagnostics.Record(ReceptionRejectionKind.CredentialRejected, ingress); return AuthenticateResult.Fail("Invalid credential."); }
        ClaimsIdentity identity = new(
        [
            new Claim(ClaimTypes.NameIdentifier, key.Value.ToString("D")),
            new Claim("vigiloom:principal-type", "report-key")
        ], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
