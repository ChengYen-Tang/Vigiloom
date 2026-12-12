using Vigiloom.Agent.Hosting;
using Vigiloom.Agent.Core.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vigiloom.Agent.Core.Updates;
using Vigiloom.Contracts.Agent;
using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;

if (args is ["check-runtime"])
{
    _ = System.Globalization.CultureInfo.GetCultureInfo("en-US");
    Console.WriteLine("Agent runtime check passed.");
    return;
}

HostApplicationBuilder? builder = AgentHost.CreateBuilder(args);
if (args is ["install-register", _]) builder.Logging.ClearProviders();
using IHost host = builder.Build();
if (args is ["install-register", string serverUrl])
{
    Uri server = IdentityClient.NormalizeServer(new Uri(serverUrl, UriKind.Absolute));
    Console.Error.Write("Vigiloom administrator username: ");
    string userName = Console.ReadLine() ?? "";
    Console.Error.Write("Vigiloom administrator password: ");
    string password = ReadSecret() ?? "";
    Console.Error.WriteLine();
    string name = Dns.GetHostName();
    string address = NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
        .Select(item => item.Address).FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))?.ToString() ?? name;
    HttpClient client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IdentityClient));
    AgentInstallationRequest request = new(userName, password, null, name, address, Guid.CreateVersion7(), RandomNumberGenerator.GetBytes(32));
    async Task<HttpResponseMessage> SendAsync(AgentInstallationRequest data)
    {
        try { return await client.PostAsJsonAsync(new Uri(server, "api/v1/agent/install"), data); }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
        { return await client.PostAsJsonAsync(new Uri(server, "api/v1/agent/install"), data); }
    }
    using HttpResponseMessage first = await SendAsync(request);
    HttpResponseMessage response = first;
    if (first.StatusCode == HttpStatusCode.Unauthorized && (await first.Content.ReadAsStringAsync()).Contains("two-factor-required", StringComparison.Ordinal))
    {
        Console.Error.Write("Two-factor code: ");
        string? code = Console.ReadLine();
        response = await SendAsync(request with { TwoFactorCode = code });
    }
    try
    {
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Agent registration failed (HTTP {(int)response.StatusCode}).");
        AgentInstallationResponse result = await response.Content.ReadFromJsonAsync<AgentInstallationResponse>() ?? throw new InvalidOperationException("Invalid registration response.");
        Console.WriteLine($"{result.DeviceId:D} {result.EnrollmentSecret}");
    }
    finally { CryptographicOperations.ZeroMemory(request.EnrollmentSecret); if (!ReferenceEquals(response, first)) response.Dispose(); }
    return;
}
if (args.Length == 1 && args[0] is "enroll" or "reset-pending-enrollment" or "rotate-credential")
{
    string? url = builder.Configuration["Vigiloom:Agent:Server"];
    string? directory = builder.Configuration["Vigiloom:Agent:StateDirectory"];
    if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? server) || string.IsNullOrWhiteSpace(directory))
        throw new InvalidOperationException("Configure Vigiloom:Agent:Server and an absolute Vigiloom:Agent:StateDirectory before managing identity.");
    IdentityClient client = host.Services.GetRequiredService<IdentityClient>();
    IdentityVault vault = new(directory);
    if (args[0] == "rotate-credential")
    {
        async Task StageUpdaterAsync(string current, string pending, CancellationToken token)
        {
            UpdateHandoff request = new() { SyncOnly = true, StageCredential = true, Credential = current, PendingCredential = pending };
            UpdateHandoffStatus status;
            if (OperatingSystem.IsWindows() && builder.Configuration["Vigiloom:Agent:UpdaterPipe"] == WindowsUpdaterClient.PipeName)
                status = await WindowsUpdaterClient.SubmitAsync(request, token);
            else if (OperatingSystem.IsLinux() && builder.Configuration["Vigiloom:Agent:UpdaterSocket"] is { Length: > 0 } socket)
                status = await LinuxUpdaterClient.SubmitAsync(socket, request, token);
            else throw new InvalidOperationException("The Updater connection must be configured before credential rotation.");
            if (status != UpdateHandoffStatus.CredentialStaged)
                throw new InvalidOperationException("The Updater did not confirm durable credential staging. Upgrade or repair the Updater before rotating.");
        }
        await client.RotateAsync(vault, server, CancellationToken.None, StageUpdaterAsync);
        Console.WriteLine("Agent credential rotation confirmed.");
        return;
    }
    bool reset = args[0] == "reset-pending-enrollment";
    if (reset)
    {
        Console.WriteLine("Only continue after an administrator has revoked the previous enrollment and any Agent it created. This discards the pending local machine secret.");
        Console.Write("Type RESET to confirm: ");
        if (Console.ReadLine() != "RESET") return;
    }
    Console.Write(reset ? "Enter newly issued enrollment data: " : "Enter enrollment data (or press Enter to resume a pending registration): ");
    string? secret = ReadSecret();
    Console.WriteLine();
    if (reset) await client.ResetPendingAsync(vault, server, secret ?? "", CancellationToken.None);
    Guid id = await client.EnrollAsync(vault, server, string.IsNullOrWhiteSpace(secret) ? null : secret, CancellationToken.None);
    Console.WriteLine($"Agent identity {id:D} registered.");
    return;
}
await host.RunAsync();

static string? ReadSecret()
{
    if (Console.IsInputRedirected)
    {
        string? line = Console.ReadLine();
        if (line?.Length > 256) throw new InvalidOperationException("Enrollment data is too long.");
        return line;
    }
    System.Text.StringBuilder? value = new();
    while (true)
    {
        ConsoleKeyInfo key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) return value.ToString();
        if (key.Key == ConsoleKey.Backspace) { if (value.Length != 0) value.Length--; }
        else if (!char.IsControl(key.KeyChar)) value.Append(key.KeyChar);
        if (value.Length > 256) throw new InvalidOperationException("Enrollment data is too long.");
    }
}
