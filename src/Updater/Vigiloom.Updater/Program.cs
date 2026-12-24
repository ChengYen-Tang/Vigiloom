using Vigiloom.Updater.Hosting;
using Vigiloom.Updater.Core.Packages;

if (args is ["fetch-dependency", ..])
{
    using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
    try
    {
        string server;
        string? credential;
        if (args is [_, _, _, string gateway])
        {
            server = gateway;
            credential = Console.ReadLine();
        }
        else if (args.Length == 3 && Environment.GetEnvironmentVariable("Vigiloom__Updater__StateDirectory") is { } state &&
            Environment.GetEnvironmentVariable("Vigiloom__Updater__Server") is { } configured)
        {
            server = configured;
            credential = await new MachineCredentialStore(state).ReadAsync(timeout.Token);
        }
        else throw new InvalidOperationException("Missing Updater configuration.");
        if (string.IsNullOrEmpty(credential)) throw new InvalidOperationException("Missing installation or Agent credential.");
        await DependencyDownload.FetchAsync(server, args[1], args[2], credential, timeout.Token);
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"Could not download the dependency from Vigiloom Server. {error.Message}");
        Environment.ExitCode = 1;
    }
    return;
}

if (args is ["recovery-status", ..])
{
    if (args is not [_, string stateDirectory])
    {
        Console.Error.WriteLine("Usage: recovery-status <absolute-state-directory>");
        Environment.ExitCode = 2;
        return;
    }
    RecoveryStatus status = await RecoveryStatusReader.ReadAsync(stateDirectory, CancellationToken.None);
    Console.WriteLine(status.ToString().ToLowerInvariant());
    Environment.ExitCode = (int)status;
    return;
}

if (args is ["check-runtime"])
{
    _ = System.Globalization.CultureInfo.GetCultureInfo("en-US");
    Console.WriteLine("Updater runtime check passed.");
    return;
}

HostApplicationBuilder? builder = UpdaterHost.CreateBuilder(args);
using IHost host = builder.Build();
await host.RunAsync();
