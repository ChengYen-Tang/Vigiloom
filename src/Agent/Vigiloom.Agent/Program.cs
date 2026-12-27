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

if (args is ["change-server", ..])
{
    Environment.ExitCode = await ChangeServerCommand.RunAsync(args[1..]);
    return;
}

if (args is ["check-runtime"])
{
    _ = System.Globalization.CultureInfo.GetCultureInfo("en-US");
    Console.WriteLine("Agent runtime check passed.");
    return;
}

HostApplicationBuilder? builder = AgentHost.CreateBuilder(args);
bool installing = args is ["install-register" or "install-prepare" or "install-complete", _];
if (installing) builder.Logging.ClearProviders();
using IHost host = builder.Build();
if (installing)
{
    Uri server = IdentityClient.NormalizeServer(new Uri(args[1], UriKind.Absolute));
    using HttpClient client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(IdentityClient));
    if (args[0] == "install-complete")
    {
        string ticket = Console.ReadLine() ?? "";
        async Task<HttpResponseMessage> CompleteAsync()
        {
            using HttpRequestMessage message = new(HttpMethod.Post, new Uri(server, "api/v1/agent/install/complete"));
            message.Headers.Authorization = new("Bearer", ticket);
            return await client.SendAsync(message);
        }
        using HttpResponseMessage result = await RetryAsync(CompleteAsync);
        await PrintRegistrationAsync(result);
        return;
    }

    bool prepare = args[0] == "install-prepare";
    Uri endpoint = new(server, prepare ? "api/v1/agent/install/prepare" : "api/v1/agent/install");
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
    AgentInstallationRequest request = new(userName, password, null, name, address, Guid.CreateVersion7(), RandomNumberGenerator.GetBytes(32));
    try
    {
        using HttpResponseMessage first = await RetryAsync(() => client.PostAsJsonAsync(endpoint, request));
        if (first.StatusCode == HttpStatusCode.Unauthorized && (await first.Content.ReadAsStringAsync()).Contains("two-factor-required", StringComparison.Ordinal))
        {
            Console.Error.Write("Two-factor code: ");
            AgentInstallationRequest second = request with { TwoFactorCode = Console.ReadLine() };
            using HttpResponseMessage response = await RetryAsync(() => client.PostAsJsonAsync(endpoint, second));
            await PrintRegistrationAsync(response, prepare);
        }
        else await PrintRegistrationAsync(first, prepare);
    }
    finally { CryptographicOperations.ZeroMemory(request.EnrollmentSecret); }
    return;

    static async Task<HttpResponseMessage> RetryAsync(Func<Task<HttpResponseMessage>> send)
    {
        try { return await send(); }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException) { return await send(); }
    }

    static async Task PrintRegistrationAsync(HttpResponseMessage response, bool ticketOnly = false)
    {
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"Agent registration failed (HTTP {(int)response.StatusCode}).");
        if (ticketOnly)
        {
            string ticket = await response.Content.ReadAsStringAsync();
            if (ticket.Length is 0 or > 8192 || ticket.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')))
                throw new InvalidOperationException("Invalid installation ticket.");
            Console.WriteLine(ticket);
            return;
        }
        AgentInstallationResponse result = await response.Content.ReadFromJsonAsync<AgentInstallationResponse>() ?? throw new InvalidOperationException("Invalid registration response.");
        Console.WriteLine($"{result.DeviceId:D} {result.EnrollmentSecret}");
    }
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
