using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Phronesis.Infrastructure.Observability;

namespace Phronesis.Api.Observability;

public sealed class ObservabilityOptions
{
    public const string Section = "Observability";

    /// <summary>OTLP endpoint (e.g. a collector or Grafana Cloud). When empty, traces and metrics are not exported.</summary>
    public Uri? OtlpEndpoint { get; init; }

    /// <summary>Sentry or a Sentry-compatible service such as GlitchTip. When empty, error tracking is off.</summary>
    public string? SentryDsn { get; init; }

    /// <summary>Fraction of requests traced (0–1). Kept low on the VPS.</summary>
    public double TraceSampleRatio { get; init; } = 0.1;
}

internal static class TelemetrySetup
{
    public const string ServiceName = "phronesis-api";

    public static WebApplicationBuilder AddPhronesisTelemetry(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(ObservabilityOptions.Section).Get<ObservabilityOptions>() ?? new();
        builder.Services.Configure<ObservabilityOptions>(builder.Configuration.GetSection(ObservabilityOptions.Section));

        if (options.OtlpEndpoint is { } endpoint)
        {
            builder.Services.AddOpenTelemetry()
                .ConfigureResource(r => r.AddService(ServiceName, serviceVersion: typeof(Program).Assembly.GetName().Version?.ToString()))
                .WithTracing(t => t
                    .SetSampler(new ParentBasedSampler(new TraceIdRatioBasedSampler(options.TraceSampleRatio)))
                    .AddAspNetCoreInstrumentation(o => o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health"))
                    .AddHttpClientInstrumentation()
                    .AddPersistenceInstrumentation()
                    .AddOtlpExporter(o => o.Endpoint = endpoint))
                .WithMetrics(m => m
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation()
                    .AddOtlpExporter(o => o.Endpoint = endpoint));
        }

        if (!string.IsNullOrWhiteSpace(options.SentryDsn))
        {
            builder.WebHost.UseSentry(o =>
            {
                o.Dsn = options.SentryDsn;
                o.Environment = builder.Environment.EnvironmentName;
                o.SendDefaultPii = false;
                o.MaxRequestBodySize = Sentry.Extensibility.RequestSize.None;
                o.TracesSampleRate = 0;
            });
        }

        return builder;
    }
}
