using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Temporalio.Extensions.Hosting;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Vigiloom.Infrastructure.Telemetry;
using Vigiloom.Infrastructure.Scheduling.Outbox;

namespace Vigiloom.Infrastructure.Work;

/// <summary>Connects a service to Temporal and starts its scoped work consumer.</summary>
public static class TemporalRegistration
{
    extension(IServiceCollection services)
    {
        public IServiceCollection AddVigiloomTemporalClient(string address, string temporalNamespace)
        {
            services.AddTemporalClient(address, temporalNamespace);
            services.AddHealthChecks().AddCheck<DependencyReadiness.Workflow>("temporal",
                HealthStatus.Degraded, timeout: DependencyReadiness.Timeout);
            services.AddScoped<ServiceWorkClient>();
            services.TryAddScoped<OutboxWriter>();
            services.AddScoped<TemporalWorkWriter>();
            services.AddScoped<EventAuditWriter>();
            services.AddScoped<IOutboxHandler, TemporalOutboxHandler>();
            return services;
        }

        public IServiceCollection AddVigiloomTemporalWorker<THandler>(string taskQueue)
            where THandler : class, IServiceWorkHandler
        {
            services.AddScoped<IServiceWorkHandler, THandler>();
            services.AddHostedTemporalWorker(taskQueue)
                .AddScopedActivities<ServiceActivities>()
                .AddWorkflow<ServiceWorkflow>();
            return services;
        }
    }
}
