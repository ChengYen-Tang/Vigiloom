using System.Net;
using System.Xml.Linq;
using Vigiloom.HostMonitoring.Esxi;
using static Vigiloom.HostMonitoring.Esxi.HostSession;

namespace Vigiloom.HostMonitoring.Tests.Esxi;

[TestClass]
public sealed class SessionTests(TestContext context)
{
    [TestMethod]
    [DataRow("host.example.net", "https://host.example.net/sdk")]
    [DataRow("192.0.2.10", "https://192.0.2.10/sdk")]
    [DataRow("2001:db8::1", "https://[2001:db8::1]/sdk")]
    public void OnlyUsesTheHostSdk(string host, string expected) => Assert.AreEqual(expected, Endpoint(host).AbsoluteUri);

    [TestMethod]
    [DataRow("http://example.net")]
    [DataRow("example.net:443")]
    [DataRow("example.net/other")]
    [DataRow("a@example.net")]
    public void RejectsNonHostInputs(string host) => Assert.Throws<ArgumentException>(() => Endpoint(host));

    [TestMethod]
    public async Task NeverSendsCredentialsToVirtualCenter()
    {
        using Exchange server = new("VirtualCenter");
        HostException error = await Assert.ThrowsAsync<HostException>(() =>
            ConnectAsync(server, "example.net", "test", "private", context.CancellationToken));
        Assert.AreEqual(HostFault.NotStandalone, error.Fault);
        Assert.AreSequenceEqual(new[] { "RetrieveServiceContent" }, server.Methods);
    }

    [TestMethod]
    public async Task KeepsSessionCookiesSeparateAndReadsAllPages()
    {
        using Exchange server = new("HostAgent");
        CancellationToken token = context.CancellationToken;
        await using (HostSession first = await ConnectAsync(server, "example.net", "one", "<&>", token))
        {
            await using (HostSession second = await ConnectAsync(server, "example.net", "two", "<&>", token))
            {
                List<InventoryObject> result = await first.InventoryAsync(token);
                Assert.HasCount(2, result);
                Assert.AreEqual("host", result[0]["name"]?.Value);
                Assert.AreEqual("vm-2", result[1].Id);
            }
        }
        Assert.AreSequenceEqual(new[] { "", "", "", "", "one", "one", "one", "two", "one" }, server.Cookies);
    }

    [TestMethod]
    public async Task HidesUpstreamFaultText()
    {
        using Exchange server = new("HostAgent");
        HostException error = await Assert.ThrowsAsync<HostException>(() =>
            ConnectAsync(server, "example.net", "invalid", "<&>", context.CancellationToken));
        Assert.AreEqual(HostFault.InvalidCredentials, error.Fault);
        Assert.DoesNotContain("sensitive", error.Message);
    }

    private sealed class Exchange(string type) : HttpMessageHandler, IHttpClientFactory
    {
        internal List<string> Methods { get; } = [];
        internal List<string> Cookies { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual("https://example.net/sdk", request.RequestUri?.AbsoluteUri);
            Assert.AreEqual(HttpMethod.Post, request.Method);
            XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/";
            XElement call = XElement.Parse(await request.Content!.ReadAsStringAsync(token)).Element(soap + "Body")!.Elements().Single();
            string method = call.Name.LocalName;
            Methods.Add(method);
            Cookies.Add(request.Headers.TryGetValues("Cookie", out IEnumerable<string>? cookies)
                ? cookies.Single().Replace("vmware_soap_session=", "", StringComparison.Ordinal) : "");
            string? user = call.Element(Vim + "userName")?.Value;
            if (method == "Login") Assert.AreEqual("<&>", call.Element(Vim + "password")?.Value);
            string body = method switch
            {
                "RetrieveServiceContent" => $"<returnval><about><apiType>{type}</apiType></about><sessionManager type='SessionManager'>session</sessionManager><viewManager type='ViewManager'>view</viewManager><rootFolder type='Folder'>root</rootFolder><propertyCollector type='PropertyCollector'>props</propertyCollector></returnval>",
                "CreateContainerView" => "<returnval type='ContainerView'>view-1</returnval>",
                "RetrievePropertiesEx" => "<returnval><token>next</token><objects><obj type='HostSystem'>ha-host</obj><propSet><name>name</name><val>host</val></propSet></objects></returnval>",
                "ContinueRetrievePropertiesEx" when call.Element(Vim + "token")?.Value == "next" => "<returnval><objects><obj type='VirtualMachine'>vm-2</obj></objects></returnval>",
                "Login" or "Logout" => "",
                _ => throw new InvalidOperationException(method)
            };
            string reply = user == "invalid"
                ? "<s:Fault><faultstring>sensitive</faultstring><detail><InvalidLoginFault/></detail></s:Fault>"
                : $"<{method}Response xmlns='urn:vim25'>{body}</{method}Response>";
            HttpResponseMessage response = new(user == "invalid" ? HttpStatusCode.InternalServerError : HttpStatusCode.OK)
            {
                Content = new StringContent($"<s:Envelope xmlns:s='{soap}'><s:Body>{reply}</s:Body></s:Envelope>")
            };
            if (method == "Login") response.Headers.Add("Set-Cookie", $"vmware_soap_session={user}; Path=/sdk; Secure; HttpOnly");
            return response;
        }
    }
}
