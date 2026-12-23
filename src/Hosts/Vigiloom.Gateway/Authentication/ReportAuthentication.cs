using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Vigiloom.Gateway.Authentication;

internal sealed class ReportAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
    UrlEncoder encoder, IHttpClientFactory clients) : RemoteBearerAuthentication(options, logger, encoder, clients)
{
    public const string SchemeName = "GatewayReportKey";
    protected override string ClientName => SchemeName;
    protected override string IdentityPath => "internal/telemetry/report-key/identity";
    protected override bool VerifyRejectedRequests => true;

    protected override async Task<Claim[]?> ReadIdentityAsync(HttpResponseMessage response, CancellationToken token)
    {
        ReportIdentity? identity = await response.Content.ReadFromJsonAsync<ReportIdentity>(cancellationToken: token);
        return identity is null || identity.KeyId == Guid.Empty ? null : [new(ClaimTypes.NameIdentifier, identity.KeyId.ToString("D"))];
    }

    private sealed record ReportIdentity(Guid KeyId);
}
