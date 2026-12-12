using Vigiloom.Updater.Hosting;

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
