using Mcm.CaseManager.Dal;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Mcm.CaseManager.Telemetry;

/// <summary>
/// OpenTelemetry: traces, metrics and logs, exported over OTLP to a collector run by MCM (or, before
/// go-live, by Rocky): plan.md section 4 and SEC-6. Off unless <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is
/// set; the exporter reads the standard <c>OTEL_*</c> variables (protocol, headers, service name).
/// SEC-8 safeguards, applied before anything is exported (<see cref="TelemetryScrubbing"/>):
/// no query strings, no database parameter values (Npgsql never records them; SQL text has
/// placeholders only), no exception messages (type and stack frames only), and the app's own
/// spans and metrics carry fixed words and counts.
/// </summary>
public static class McmTelemetrySetup
{
    public const string ServiceName = "mcm-casemanager";

    /// <summary>The setting (an environment variable) that turns export on.</summary>
    public const string EndpointSetting = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>Adds OpenTelemetry with OTLP export when a collector is configured; returns whether it did.</summary>
    public static bool AddMcmTelemetry(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (string.IsNullOrWhiteSpace(builder.Configuration[EndpointSetting]))
            return false;
        builder.Services.AddMcmOpenTelemetry(
            tracing => tracing.AddOtlpExporter(),
            metrics => metrics.AddOtlpExporter(),
            logging => logging.AddOtlpExporter());
        return true;
    }

    /// <summary>
    /// The instrumentation and safeguards, with the exporters the caller adds (OTLP in the app,
    /// a capture in the tests). The scrubbing processors are added first, so every exporter sees
    /// only scrubbed data.
    /// </summary>
    public static IServiceCollection AddMcmOpenTelemetry(this IServiceCollection services,
        Action<TracerProviderBuilder> exportTraces, Action<MeterProviderBuilder> exportMetrics, Action<LoggerProviderBuilder> exportLogs)
    {
        ArgumentNullException.ThrowIfNull(exportTraces);
        ArgumentNullException.ThrowIfNull(exportMetrics);
        ArgumentNullException.ThrowIfNull(exportLogs);
        TelemetryScrubbing.ScrubRecordedExceptions();
        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(ServiceName,
                serviceVersion: typeof(McmTelemetrySetup).Assembly.GetName().Version?.ToString()))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(McmTelemetry.Name)
                    .AddSource("Npgsql")
                    .AddAspNetCoreInstrumentation(options =>
                    {
                        // Probes every few seconds would drown the real requests.
                        options.Filter = http => !IsHealthProbe(http.Request.Path);
                        options.RecordException = false;
                    })
                    .AddHttpClientInstrumentation(options => options.RecordException = false)
                    .AddProcessor(new TelemetryScrubbing.SpanScrubber());
                exportTraces(tracing);
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(McmTelemetry.Name)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation()
                    .AddNpgsqlInstrumentation();
                exportMetrics(metrics);
            })
            .WithLogging(logging =>
            {
                logging.AddProcessor(new TelemetryScrubbing.LogScrubber());
                exportLogs(logging);
            }, options =>
            {
                options.IncludeFormattedMessage = true;
                // Scopes carry request paths and the like; the trace and span ids already tie a log to its request.
                options.IncludeScopes = false;
            });
        return services;
    }

    /// <summary>The health probes, which are left out of traces (their database checks too).</summary>
    public static bool IsHealthProbe(PathString path) =>
        path.StartsWithSegments("/healthz") || path.StartsWithSegments("/readyz");

    /// <summary>
    /// Leaves the health probes' work out of traces: a probe every few seconds would bury the real
    /// requests, and without its request span each database check would show as a trace of its own.
    /// </summary>
    public static IApplicationBuilder UseMcmTelemetry(this IApplicationBuilder app) =>
        app.UseWhen(http => IsHealthProbe(http.Request.Path), probes => probes.Use(async (http, next) =>
        {
            using (SuppressInstrumentationScope.Begin())
                await next(http);
        }));

    /// <summary>
    /// Starts the providers before the host does, so the startup migrations (which run before
    /// the host starts) are traced and timed too. Does nothing when telemetry is off.
    /// </summary>
    public static void StartMcmTelemetry(this IServiceProvider services)
    {
        _ = services.GetService<TracerProvider>();
        _ = services.GetService<MeterProvider>();
        _ = services.GetService<LoggerProvider>();
    }
}
