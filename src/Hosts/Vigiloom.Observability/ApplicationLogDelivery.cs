using System.Net.Http.Json;
using System.Text.Json;
using Vigiloom.Contracts.Operations;
using Vigiloom.Observability.Application.Telemetry;

namespace Vigiloom.Observability;

internal sealed class ApplicationLogDelivery(HttpClient client) : IApplicationLogDelivery
{
    public Task<LogReceipt> SendSourcesAsync(ApplicationLogBatch[] batches, CancellationToken token) =>
        SubmitAsync("internal/v1/application-logs/sources", batches, token);

    public Task<LogReceipt> SendAsync(ApplicationLogBatch batch, CancellationToken token) =>
        SubmitAsync("internal/v1/application-logs/grouped", batch, token);

    public Task<LogReceipt> ReserveAsync(ApplicationLogReservation request, CancellationToken token) =>
        SubmitAsync("internal/v1/application-logs/reservations", request, token);

    private async Task<LogReceipt> SubmitAsync<T>(string route, T request, CancellationToken token)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(route, request, token);
        try
        {
            LogReceipt receipt = await response.Content.ReadFromJsonAsync<LogReceipt>(cancellationToken: token)
                ?? throw new HttpRequestException("The Log service returned an empty response.");
            if (response.IsSuccessStatusCode != (receipt.Status == LogReceiptStatus.Accepted))
                throw new HttpRequestException("The Log service returned an inconsistent response.");
            return receipt;
        }
        catch (JsonException error) { throw new HttpRequestException("The Log service returned an invalid response.", error); }
    }
}
