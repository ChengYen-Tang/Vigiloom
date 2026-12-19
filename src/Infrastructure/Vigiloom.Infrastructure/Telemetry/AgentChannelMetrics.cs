using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Vigiloom.Infrastructure.Telemetry;

public static class AgentChannelMetrics
{
    // Keep the trace, failed handshakes and negotiation metrics. A connected socket's
    // lifetime is not HTTP request latency.
    public static void SeparateAgentChannelDuration(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.Equals("/api/v1/agent/channel", StringComparison.OrdinalIgnoreCase) &&
                context.Features.Get<IHttpMetricsTagsFeature>() is { } metrics)
            {
                context.Response.OnStarting(() =>
                {
                    if (context.Response.StatusCode == StatusCodes.Status101SwitchingProtocols ||
                        (HttpMethods.IsConnect(context.Request.Method) && context.Response.StatusCode == StatusCodes.Status200OK))
                        metrics.MetricsDisabled = true;
                    return Task.CompletedTask;
                });
            }
            await next(context);
        });
}
