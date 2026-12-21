using Vigiloom.Infrastructure.Telemetry;
using Vigiloom.Infrastructure.Persistence;
using Vigiloom.Identity.Application;
using Vigiloom.Identity.Persistence;
using Vigiloom.Identity;
using Vigiloom.Contracts.Identity;
using Vigiloom.Contracts.Operations;
using Vigiloom.Infrastructure.Security;
using Vigiloom.Identity.Application.Retention;
using Microsoft.AspNetCore.Identity;
using Vigiloom.Identity.Domain;

WebApplicationBuilder? builder = WebApplication.CreateBuilder(args);
builder.AddVigiloomSelfTelemetry("Vigiloom.Identity");
builder.Services.AddHealthChecks().AddCheck<DatabaseReadiness<IdentityAccessDbContext>>("database", timeout: DependencyReadiness.Timeout);
builder.Services.AddVigiloomDataProtection(builder.Configuration);
builder.Services.AddAuthorization(options => options.AddPolicy(BuiltInRoles.Administrator, policy => policy.RequireRole(BuiltInRoles.Administrator)));
builder.Services.AddModuleSqlServer<IdentityAccessDbContext>(
    _ => builder.Configuration.GetConnectionString("VigiloomIdentity")
        ?? throw new InvalidOperationException("ConnectionStrings:VigiloomIdentity is required."), "identity");
builder.Services.AddIdentityAccessOperations();
builder.Services.AddScoped<AdministratorActorValidator>();
builder.Services.AddScoped<AccountActorValidator>();
builder.Services.AddScoped<IdentityAuditFeed>();
builder.Services.AddScoped<IdentityAuditRetention>();
builder.Services.AddScoped<IndependentIdentityAuditRetention>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddAuthentication().AddIdentityCookies();
builder.Services.AddIdentityCore<Account>().AddSignInManager();

WebApplication? app = builder.Build();
app.MapHealthChecks("/health/ready").AllowAnonymous();
app.MapIdentitySessionEndpoints();
app.MapCredentialManagementEndpoints();
app.MapExportGrants();
app.MapAccountManagementEndpoints();
app.MapAccountPasswordEndpoints();
app.MapTwoFactorSettingsEndpoints();
app.MapIdentityAuditEndpoints();
app.MapPost("/internal/identity/audit/retention/count", async (AuditRetentionRequest request, IndependentIdentityAuditRetention retention, CancellationToken token) =>
    request.Cutoff.Offset != TimeSpan.Zero ? Results.BadRequest() : Results.Ok(await retention.CountAsync(request.Cutoff, token)));
app.MapPost("/internal/identity/audit/retention/delete", async (AuditRetentionRequest request, IndependentIdentityAuditRetention retention, CancellationToken token) =>
    request.Cutoff.Offset != TimeSpan.Zero || request.BatchSize is < 1 or > 500 ? Results.BadRequest() : Results.Ok(await retention.DeleteBatchAsync(request.Cutoff, request.BatchSize, token)));

// This endpoint is for trusted internal service traffic and must not be exposed by the gateway.
app.MapPost("/internal/identity/api-credentials/validate", (VerifyApiCredentialRequest request, HttpContext context,
    ApiCredentialVerifier verifier, CancellationToken token) => ValidateCredentialAsync(request, context, verifier, false, token));
app.MapPost("/internal/identity/mcp-credentials/validate", (VerifyApiCredentialRequest request, HttpContext context,
    ApiCredentialVerifier verifier, CancellationToken token) => ValidateCredentialAsync(request, context, verifier, true, token));

static async Task<IResult> ValidateCredentialAsync(VerifyApiCredentialRequest request, HttpContext context,
    ApiCredentialVerifier verifier, bool isMcp, CancellationToken token)
{
    context.Response.Headers.CacheControl = "no-store";
    if (string.IsNullOrEmpty(request.Value) || !request.Value.StartsWith("vlg_", StringComparison.OrdinalIgnoreCase))
        return Results.Unauthorized();
    VerifiedApiCredential? credential = await verifier.VerifyAsync(request.Value[4..], token, isMcp);
    return credential is null
        ? Results.Unauthorized()
        : Results.Ok(new VerifiedApiCredentialResponse(credential.Id, credential.Name, credential.CanWrite));
}

app.Run();

public partial class Program;
