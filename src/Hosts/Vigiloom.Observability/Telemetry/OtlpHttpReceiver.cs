using System.Data.Common;
using Google.Protobuf;
using Microsoft.Net.Http.Headers;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Observability.Application;
using Vigiloom.Observability.Authentication;

namespace Vigiloom.Observability.Telemetry;

/// <summary>Bounded admission for authenticated OTLP/HTTP requests.</summary>
internal sealed class OtlpConcurrency : IDisposable
{
    internal SemaphoreSlim Gate { get; } = new(4, 4);
    public void Dispose() => Gate.Dispose();
}

internal static class OtlpHttpReceiver
{
    internal static async Task<IResult> ReceiveAsync<TRequest, TResponse>(HttpContext context,
        MessageParser<TRequest> parser, Func<AuthenticatedSource, TRequest, CancellationToken, Task<ExportResult>> export,
        Func<ExportResult, TResponse> response, CancellationToken token, ReceptionRejectionDiagnostics? diagnostics = null,
        AuthenticatedSource? internalSource = null)
        where TRequest : class, IMessage<TRequest>
        where TResponse : IMessage
    {
        AuthenticatedSource? source = internalSource ?? ServiceSourceCredentialHandler.FromPrincipal(context.User);
        if (source is null)
            return OtlpResponse.Failure(StatusCodes.Status401Unauthorized, "A valid service source credential is required.");
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out MediaTypeHeaderValue? contentType) ||
            !string.Equals(contentType.MediaType.Value, OtlpResponse.ContentType, StringComparison.OrdinalIgnoreCase))
            return OtlpResponse.Failure(StatusCodes.Status415UnsupportedMediaType, "Expected application/x-protobuf.");
        OtlpBody<TRequest> body = await OtlpBodyReader.ReadAsync(context.Request, parser, token);
        if (body.Status != OtlpBodyStatus.Success || body.Message is null)
            return body.Status switch
            {
                OtlpBodyStatus.TooLarge => OtlpResponse.Failure(StatusCodes.Status413PayloadTooLarge, "Telemetry request is too large."),
                OtlpBodyStatus.UnsupportedEncoding => OtlpResponse.Failure(StatusCodes.Status415UnsupportedMediaType, "Unsupported content encoding."),
                _ => OtlpResponse.Failure(StatusCodes.Status400BadRequest, "Invalid telemetry request.")
            };
        try
        {
            ExportResult result = await export(source, body.Message, token);
            if (result.Status == ExportStatus.Unauthorized) diagnostics?.Record(ReceptionRejectionKind.SourceUnavailable, ReceptionIngress.Otlp, source.SourceId);
            if (result.ServiceNotAuthorized) diagnostics?.Record(ReceptionRejectionKind.ServiceNotAuthorized, ReceptionIngress.Otlp, source.SourceId);
            return OtlpResponse.FromResult(context, result, response);
        }
        catch (DbException)
        {
            return OtlpResponse.Failure(StatusCodes.Status503ServiceUnavailable, "Telemetry storage is unavailable; retry later.");
        }
        catch (TimeoutException)
        {
            return OtlpResponse.Failure(StatusCodes.Status503ServiceUnavailable, "Telemetry storage timed out; retry later.");
        }
        catch (HttpRequestException)
        {
            return OtlpResponse.Failure(StatusCodes.Status503ServiceUnavailable, "A telemetry dependency is unavailable; retry later.");
        }
    }
}
