using System.Net;
using System.Security.Cryptography;
using System.Xml;
using Microsoft.AspNetCore.DataProtection;
using Vigiloom.Contracts.Devices;
using Vigiloom.Infrastructure.Security;

namespace Vigiloom.HostMonitoring.Esxi;

internal sealed record PollResult(EsxiStatus Status, HostSnapshot? Snapshot = null, EsxiDiagnostics? Diagnostics = null);

internal sealed class Collector(IHttpClientFactory clients, IDataProtectionProvider keys, NetworkCounters counters, TimeProvider clock)
{
    internal async Task<EsxiStatus> TestAsync(string address, EsxiLogin login, CancellationToken token)
    {
        try
        {
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(12));
            await using HostSession session = await HostSession.ConnectAsync(clients, address, login.Username, login.Password, limit.Token);
            List<InventoryObject> hosts = await session.InventoryAsync(limit.Token);
            return Mapping.Snapshot(hosts, clock.GetUtcNow()).Inventory.Partial ? EsxiStatus.Partial : EsxiStatus.Connected;
        }
        catch (Exception error) when (!token.IsCancellationRequested && Expected(error)) { return Status(error); }
    }

    internal async Task<PollResult> CollectAsync(EsxiTarget target, CancellationToken token)
    {
        try
        {
            EsxiLogin login = EsxiCredentials.Open(keys, target);
            await using HostSession session = await HostSession.ConnectAsync(clients, target.Address, login.Username, login.Password, token);
            List<InventoryObject> objects = await session.InventoryAsync(token);
            HostSnapshot snapshot = Mapping.Snapshot(objects, clock.GetUtcNow());
            bool partial = snapshot.Inventory.Partial;
            try
            {
                using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                snapshot = await counters.CollectAsync(session, target, objects, snapshot, limit.Token);
            }
            catch (Exception error) when (!token.IsCancellationRequested && Expected(error)) { partial = true; }
            EsxiDiagnostics diagnostics;
            try
            {
                using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(8));
                diagnostics = await Diagnostics.ReadAsync(session, limit.Token);
            }
            catch (Exception error) when (!token.IsCancellationRequested && Expected(error))
            {
                diagnostics = new(Status(error), []);
            }
            partial |= diagnostics.Status != EsxiStatus.Connected;
            string hostId = objects.Single(row => row.Type == "HostSystem").Id;
            snapshot = snapshot with { Runtime = await RuntimeReader.ReadAsync(session, hostId, snapshot.Sample.Time, token) };
            return new(partial ? EsxiStatus.Partial : EsxiStatus.Connected, snapshot, diagnostics);
        }
        catch (Exception error) when (Expected(error)) { return new(Status(error)); }
    }

    internal static bool Expected(Exception error) => error is HostException or HttpRequestException or OperationCanceledException or
        XmlException or CookieException or CryptographicException or InvalidDataException or ArgumentException;

    internal static EsxiStatus Status(Exception error) => error switch
    {
        HostException { Fault: HostFault.InvalidCredentials } => EsxiStatus.InvalidCredentials,
        HostException { Fault: HostFault.NotStandalone } => EsxiStatus.NotStandalone,
        HostException { Fault: HostFault.AccessDenied } => EsxiStatus.AccessDenied,
        HostException { Fault: HostFault.InvalidResponse } or XmlException or CookieException => EsxiStatus.InvalidResponse,
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } => EsxiStatus.CertificateError,
        OperationCanceledException => EsxiStatus.Timeout,
        CryptographicException or InvalidDataException => EsxiStatus.CredentialError,
        _ => EsxiStatus.Unavailable
    };
}
