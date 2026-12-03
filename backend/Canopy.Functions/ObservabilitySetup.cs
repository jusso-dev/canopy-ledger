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
        var hasOtlp = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT"));
        var appInsights = Environment.GetEnvironmentVariable("APPLICATIONINSIGHTS_CONNECTION_STRING");
        var hasAppInsights = !string.IsNullOrWhiteSpace(appInsights);

        services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService("canopy-ledger", serviceVersion: CanopyTelemetry.Version))
            .WithTracing(t =>
            {
                t.AddSource(CanopyTelemetry.SourceName).AddHttpClientInstrumentation(o => o.RecordException = false);
                if (hasOtlp) t.AddOtlpExporter();
                if (hasAppInsights) t.AddAzureMonitorTraceExporter(o => o.ConnectionString = appInsights);
            })
            .WithMetrics(m =>
            {
                m.AddMeter(CanopyTelemetry.MeterName).AddHttpClientInstrumentation();
                if (hasOtlp) m.AddOtlpExporter();
                if (hasAppInsights) m.AddAzureMonitorMetricExporter(o => o.ConnectionString = appInsights);
            });

        return services;
    }
}
