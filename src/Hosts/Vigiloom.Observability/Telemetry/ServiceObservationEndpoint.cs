using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vigiloom.Contracts.Services;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Observability.Persistence;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Authentication;

namespace Vigiloom.Observability.Telemetry;

internal static class ServiceObservationEndpoint
{
    public const int MaximumBytes = 2048;
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 4
    };

    public static async Task<IResult> ReceiveAsync(HttpContext context, IDbContextFactory<ServiceObservabilityDbContext> contexts, CancellationToken token, ReceptionRejectionDiagnostics? diagnostics = null)
    {
        if (context.Request.Headers.ContainsKey("Content-Encoding") || !context.Request.HasJsonContentType())
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (context.Request.ContentLength > MaximumBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaximumBytes + 1);
        try
        {
            int count = 0;
            try
            {
                while (count <= MaximumBytes)
                {
                    int read = await context.Request.Body.ReadAsync(buffer.AsMemory(count, MaximumBytes + 1 - count), token);
                    if (read == 0) break;
                    count += read;
                }
            }
            catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
            { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
            if (count > MaximumBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            ServiceObservation? observation;
            try { observation = JsonSerializer.Deserialize<ServiceObservation>(buffer.AsSpan(0, count), Options); }
            catch (JsonException) { return Results.BadRequest(); }
            Guid? keyId = ReportKeyHandler.FromPrincipal(context.User);
            if (observation is null || keyId is null || observation.ServiceNamespace is { Length: > 128 } ||
                observation.ServiceNamespace is { } serviceNamespace && !ResourceIdentity.IsValidUnicode(serviceNamespace))
                return Results.BadRequest();
            try
            {
                await using ServiceObservabilityDbContext db = await contexts.CreateDbContextAsync(token);
                byte[] ns = System.Text.Encoding.Unicode.GetBytes(Domain.ServiceCandidate.ValidNamespace(observation.ServiceNamespace));
                if (await db.Services.AsNoTracking().AnyAsync(x => !x.IsSelf && x.ReportKeyId == keyId &&
                    x.ServiceKey == observation.ServiceKey && x.Environment == observation.Environment &&
                    x.ServiceNamespaceBytes == ns && x.RevokedAt == null && x.ArchivedAt == null, token))
                    return Results.NoContent();

                diagnostics?.Record(ReceptionRejectionKind.ServiceNotAuthorized, ReceptionIngress.Discovery);
                return Results.Unauthorized();
            }
            catch (ArgumentException) { return Results.BadRequest(); }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
