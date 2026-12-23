using System.Diagnostics.Metrics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Vigiloom.Infrastructure.Telemetry;

/// <summary>Identity and receiver used by one Vigiloom service instance.</summary>
public sealed record SelfTelemetryIdentity(string ServiceName, string Environment, string InstanceId, Uri Receiver);

/// <summary>Exports this service's telemetry to Vigiloom's trusted internal receiver.</summary>
public static class SelfTelemetryRegistration
{
    private const string MeterName = "Vigiloom.Self";
    private static readonly Meter Meter = new(MeterName);

    static SelfTelemetryRegistration() => Meter.CreateObservableGauge("vigiloom.service.running", () => 1,
        description: "The Vigiloom process is running; this does not indicate service health.");

    public static void AddVigiloomSelfTelemetry(this IHostApplicationBuilder builder, string serviceName)
    {
        if (!builder.Configuration.GetValue("Vigiloom:SelfTelemetry:Enabled", true)) return;
        string? address = builder.Configuration["Vigiloom:SelfTelemetry:Url"];
        if (string.IsNullOrWhiteSpace(address)) address = builder.Configuration["Services:Observability:Url"];
        if (string.IsNullOrWhiteSpace(address)) address = builder.Environment.IsDevelopment() ? "http://localhost:5057" : "http://vigiloom-observability";
        Uri endpoint = new(address.TrimEnd('/') + "/internal/v1/self-otlp/");
        string? configuredInstance = builder.Configuration["Vigiloom:SelfTelemetry:InstanceId"]?.Trim();
        bool inContainer = bool.TryParse(builder.Configuration["DOTNET_RUNNING_IN_CONTAINER"], out bool container) && container;
        string instance = !string.IsNullOrEmpty(configuredInstance)
            ? configuredInstance.Replace("{MachineName}", Environment.MachineName, StringComparison.Ordinal)
            : inContainer ? Environment.MachineName : $"{Environment.MachineName}-{Guid.CreateVersion7():N}";
        if (instance.Length > 256) throw new ArgumentException("The self telemetry instance ID must not exceed 256 characters.");
        builder.Services.AddSingleton(new SelfTelemetryIdentity(serviceName, builder.Environment.EnvironmentName, instance, new Uri(address.TrimEnd('/') + "/")));
        builder.Services.AddHealthChecks();
        builder.Services.AddServiceDiscovery();
        builder.Services.AddHttpClient("Vigiloom.SelfHealth").AddServiceDiscovery();
        builder.Services.AddHostedService<SelfHealthReporter>();
        bool detailedMetrics = builder.Configuration.GetValue("Vigiloom:SelfTelemetry:DetailedMetrics", false);
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>("Microsoft", LogLevel.Warning);
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>("System", LogLevel.Warning);
        // Never feed exporter diagnostics back into the same exporter.
        builder.Logging.AddFilter<OpenTelemetryLoggerProvider>("OpenTelemetry", LogLevel.None);
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName, serviceInstanceId: instance)
                .AddAttributes([new KeyValuePair<string, object>("deployment.environment.name", builder.Environment.EnvironmentName)]))
            .WithTracing(tracing => tracing.AddAspNetCoreInstrumentation(options =>
                    options.Filter = context => !context.Request.Path.StartsWithSegments("/internal/v1/self-otlp"))
                .AddHttpClientInstrumentation(options => options.FilterHttpRequestMessage = request =>
                    request.RequestUri?.AbsolutePath.StartsWith("/internal/v1/self-otlp", StringComparison.OrdinalIgnoreCase) != true))
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(MeterName).AddAspNetCoreInstrumentation();
                if (detailedMetrics) metrics.AddHttpClientInstrumentation();
                else metrics.AddView(instrument => instrument.Name is "vigiloom.service.running" or "http.server.request.duration"
                    ? null : MetricStreamConfiguration.Drop);
            })
            .WithLogging(_ => { }, options => { options.IncludeFormattedMessage = true; options.IncludeScopes = true; })
            .UseOtlpExporter(OtlpExportProtocol.HttpProtobuf, endpoint);
    }
}
