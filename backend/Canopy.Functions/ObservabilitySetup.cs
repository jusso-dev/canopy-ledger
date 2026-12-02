using Azure.Monitor.OpenTelemetry.Exporter;
using Canopy.Core.Observability;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Canopy.Functions;

public static class ObservabilitySetup
{
    public static IServiceCollection AddCanopyOpenTelemetry(this IServiceCollection services)
    {
        var otlpEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT");
        var appInsightsConnectionString = Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_CONNECTION_STRING");

        var hasOtlp = !string.IsNullOrWhiteSpace(otlpEndpoint);
        var hasAppInsights = !string.IsNullOrWhiteSpace(appInsightsConnectionString);

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                serviceName: "canopy-ledger",
                serviceVersion: CanopyTelemetry.Version))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(CanopyTelemetry.SourceName)
                    .AddHttpClientInstrumentation(options =>
                    {
                        options.RecordException = false;
                    });

                if (hasOtlp)
                {
                    tracing.AddOtlpExporter();
                }

                if (hasAppInsights)
                {
                    tracing.AddAzureMonitorTraceExporter(options =>
                    {
                        options.ConnectionString = appInsightsConnectionString;
                    });
                }
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(CanopyTelemetry.MeterName)
                    .AddHttpClientInstrumentation();

                if (hasOtlp)
                {
                    metrics.AddOtlpExporter();
                }

                if (hasAppInsights)
                {
                    metrics.AddAzureMonitorMetricExporter(options =>
                    {
                        options.ConnectionString = appInsightsConnectionString;
                    });
                }
            });

        return services;
    }
}
