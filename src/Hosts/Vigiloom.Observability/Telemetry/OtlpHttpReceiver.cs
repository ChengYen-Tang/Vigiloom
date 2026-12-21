using System.Data.Common;
using Google.Protobuf;
using Microsoft.Net.Http.Headers;
using Vigiloom.Observability.Application.Telemetry;
using Vigiloom.Infrastructure.Messaging;
using Vigiloom.Observability.Application;

namespace Vigiloom.Observability.Telemetry;

internal static class OtlpHttpReceiver
{
    internal static async Task<IResult> ReceiveAsync<TRequest, TResponse>(HttpContext context,
        MessageParser<TRequest> parser, Func<AuthenticatedSource?, TRequest, CancellationToken, Task<ExportResult>> export,
        Func<ExportResult, TResponse> response, CancellationToken token, ReceptionRejectionDiagnostics? diagnostics = null,
        AuthenticatedSource? internalSource = null)
        where TRequest : class, IMessage<TRequest>
        where TResponse : IMessage
    {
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
            ExportResult result = await export(internalSource, body.Message, token);
            if (result.Status is ExportStatus.Complete or ExportStatus.Partial)
                context.RequestServices?.GetService<ChangeSignals>()?.Mark(ChangeArea.Application);
            if (result.Status == ExportStatus.Unauthorized) diagnostics?.Record(ReceptionRejectionKind.SourceUnavailable, ReceptionIngress.Otlp, internalSource?.SourceId);
            if (result.ServiceNotAuthorized) diagnostics?.Record(ReceptionRejectionKind.ServiceNotAuthorized, ReceptionIngress.Otlp, internalSource?.SourceId);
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
