using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Vigiloom.Web.Tests.Fixtures;

internal static class TelemetryTestHost
{
    internal static void RemoveWorkers(IServiceCollection services)
    {
        foreach (ServiceDescriptor? descriptor in services.Where(item => item.ServiceType == typeof(IHostedService) &&
            (item.ImplementationType?.Name is "SelfHealthReporter" or "HealthWorker" or "HealthPolicyWorker" or "HealthExpiryWorker" or "WorkDispatcher" or "LineAggregationWorker" ||
             item.ImplementationFactory?.Method.Name.Contains("AddHostedTemporalWorker", StringComparison.Ordinal) == true ||
             item.ImplementationFactory?.Method.Name.Contains("AddVigiloomEventReceiver", StringComparison.Ordinal) == true)).ToArray())
            services.Remove(descriptor);
    }
}
