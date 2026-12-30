using System.Runtime.Versioning;
using System.ServiceProcess;
using Vigiloom.Agent.Core.Identity;

namespace Vigiloom.Agent.Hosting;

internal static class ChangeServerCommand
{
    private static readonly TimeSpan MaintenanceTimeout = TimeSpan.FromMinutes(4);

    public static async Task<int> RunAsync(string[] args)
    {
        if (OperatingSystem.IsWindows())
        {
            using MaintenanceService service = new();
            ServiceBase.Run(service);
            return service.ExitCode;
        }
        try
        {
            await ExecuteAsync(args);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Agent server change failed ({error.GetType().Name}). Check the configured URL, connectivity and registration.");
            return 1;
        }
    }

    private static async Task ExecuteAsync(string[] args)
    {
        if (args is not ["apply" or "restore", string address, string device])
            throw new ArgumentException("Use the change-server script from the Agent bundle.");
        IdentityVault vault = new(Environment.GetEnvironmentVariable("Vigiloom__Agent__StateDirectory")!);
        Uri current = new(Environment.GetEnvironmentVariable("Vigiloom__Agent__Server")!, UriKind.Absolute);
        Uri destination = new(address, UriKind.Absolute);
        if (bool.TryParse(Environment.GetEnvironmentVariable("VIGILOOM_AGENT_VERIFY_CERTIFICATE"), out bool verify)
            && verify && destination.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Certificate verification requires HTTPS.");

        using CancellationTokenSource deadline = new(MaintenanceTimeout);
        if (args[0] == "restore")
        {
            await ServerChange.RestoreAsync(vault, destination, current, deadline.Token);
            return;
        }
        using HttpClient client = CreateVerificationClient();
        await new ServerChange(client).ApplyAsync(vault, current, destination, Guid.ParseExact(device, "D"), deadline.Token);
    }

    internal static HttpClient CreateVerificationClient()
    {
        // This one-shot request shares the maintenance deadline with vault access and rebinding.
        SocketsHttpHandler handler = AgentHost.CreateHandler();
        handler.ConnectTimeout = MaintenanceTimeout;
        return new HttpClient(handler) { Timeout = MaintenanceTimeout, MaxResponseContentBufferSize = 4096 };
    }

    // SCM starts the helper under the installed virtual account so DPAPI stays scoped
    // to that account. Running signals completion; the script then stops the helper.
    [SupportedOSPlatform("windows")]
    private sealed class MaintenanceService : ServiceBase
    {
        public MaintenanceService() => ServiceName = "Vigiloom Agent";

        protected override void OnStart(string[] args)
        {
            RequestAdditionalTime(MaintenanceTimeout + TimeSpan.FromMinutes(1));
            ExecuteAsync(args).GetAwaiter().GetResult();
        }
    }
}
