using System.Net;
using System.Net.Security;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Vigiloom.HostMonitoring.Esxi;

internal enum HostFault { InvalidCredentials, AccessDenied, NotStandalone, InvalidResponse, Unavailable }

internal sealed class HostException(HostFault fault) : Exception(fault.ToString())
{
    public HostFault Fault => fault;
}

// A single poll owns one authenticated session. Only the transport is pooled.
internal sealed class HostSession : IAsyncDisposable
{
    internal static readonly XNamespace Vim = "urn:vim25";
    internal static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private readonly HttpClient client;
    private readonly Uri endpoint;
    private readonly CookieContainer cookies = new();
    private XElement content = null!;

    private HostSession(HttpClient client, Uri endpoint)
    {
        this.client = client;
        this.endpoint = endpoint;
    }

    internal static void RegisterClient(IServiceCollection services, IConfiguration configuration)
    {
        bool verify = configuration.GetValue<bool>("Vigiloom:Esxi:VerifyCertificate");
        services.AddHttpClient(nameof(HostSession), client =>
        {
            client.Timeout = TimeSpan.FromSeconds(12);
            client.MaxResponseContentBufferSize = 32 * 1024 * 1024;
        }).ConfigurePrimaryHttpMessageHandler(() =>
        {
            SocketsHttpHandler handler = new()
            {
                UseCookies = false, AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            // Standalone ESXi hosts commonly present a self-signed management certificate.
            // This exception applies only to the dedicated, non-redirecting ESXi client.
            if (!verify)
                handler.SslOptions.RemoteCertificateValidationCallback = static (_, certificate, _, errors) =>
                    certificate is not null && (errors & SslPolicyErrors.RemoteCertificateNotAvailable) == 0;
            return handler;
        });
    }

    internal static Uri Endpoint(string host)
    {
        if (Uri.CheckHostName(host) is UriHostNameType.Unknown or UriHostNameType.Basic ||
            host.Contains('%') || host.Contains('@'))
            throw new ArgumentException("Invalid ESXi host.", nameof(host));
        return new UriBuilder(Uri.UriSchemeHttps, host, 443, "/sdk").Uri;
    }

    internal static async Task<HostSession> ConnectAsync(IHttpClientFactory clients, string host, string username,
        string password, CancellationToken token)
    {
        Uri endpoint = Endpoint(host);
        HostSession session = new(clients.CreateClient(nameof(HostSession)), endpoint);
        try
        {
            XElement response = await session.SendAsync("RetrieveServiceContent", token,
                Reference("_this", "ServiceInstance", "ServiceInstance"));
            session.content = response.Element(Vim + "returnval") ?? throw new HostException(HostFault.InvalidResponse);
            if (session.content.Element(Vim + "about")?.Element(Vim + "apiType")?.Value != "HostAgent")
                throw new HostException(HostFault.NotStandalone);
            await session.SendAsync("Login", token, session.Manager("sessionManager"),
                new XElement(Vim + "userName", username), new XElement(Vim + "password", password));
            if (session.cookies.GetCookies(endpoint)["vmware_soap_session"] is null)
                throw new HostException(HostFault.InvalidResponse);
            return session;
        }
        catch
        {
            session.client.Dispose();
            throw;
        }
    }

    internal static XElement Reference(string field, string type, string id) =>
        new(Vim + field, new XAttribute("type", type), id);

    internal XElement Manager(string name, string field = "_this")
    {
        XElement? reference = content.Element(Vim + name);
        if (reference?.Attribute("type") is not XAttribute type || string.IsNullOrEmpty(reference.Value))
            throw new HostException(HostFault.InvalidResponse);
        return Reference(field, type.Value, reference.Value);
    }

    internal async Task<XElement> SendAsync(string method, CancellationToken token, params XElement[] arguments)
    {
        XElement envelope = new(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "soap", Soap),
            new XAttribute(XNamespace.Xmlns + "xsi", Xsi),
            new XElement(Soap + "Body", new XElement(Vim + method, arguments)));
        using HttpRequestMessage request = new(HttpMethod.Post, endpoint);
        request.Headers.Add("SOAPAction", "\"urn:vim25/6.5\"");
        string cookie = cookies.GetCookieHeader(endpoint);
        if (cookie.Length > 0) request.Headers.Add("Cookie", cookie);
        request.Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml");
        using HttpResponseMessage response = await client.SendAsync(request, token);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new HostException(HostFault.InvalidCredentials);
        if (response.StatusCode == HttpStatusCode.Forbidden) throw new HostException(HostFault.AccessDenied);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.InternalServerError)
            throw new HostException(HostFault.Unavailable);
        if (response.Headers.TryGetValues("Set-Cookie", out IEnumerable<string>? values))
            foreach (string value in values) cookies.SetCookies(endpoint, value);

        using Stream stream = await response.Content.ReadAsStreamAsync(token);
        using XmlReader reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, Async = true, MaxCharactersInDocument = 32 * 1024 * 1024
        });
        XElement root = await XElement.LoadAsync(reader, LoadOptions.None, token);
        XElement? body = root.Element(Soap + "Body");
        if (body?.Element(Soap + "Fault") is XElement fault)
        {
            string? reason = fault.Elements().FirstOrDefault(node => node.Name.LocalName == "detail")?.Elements().FirstOrDefault()?.Name.LocalName;
            throw new HostException(reason switch
            {
                "InvalidLoginFault" or "NotAuthenticatedFault" => HostFault.InvalidCredentials,
                "NoPermissionFault" => HostFault.AccessDenied,
                _ => HostFault.Unavailable
            });
        }
        return response.IsSuccessStatusCode && body?.Element(Vim + (method + "Response")) is XElement result
            ? result : throw new HostException(HostFault.InvalidResponse);
    }

    public async ValueTask DisposeAsync()
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(2));
        try { await SendAsync("Logout", timeout.Token, Manager("sessionManager")); }
        catch (Exception error) when (error is HostException or HttpRequestException or OperationCanceledException or XmlException or CookieException)
        {
            // A failed logout cannot invalidate the snapshot already read.
        }
        finally { client.Dispose(); }
    }
}
