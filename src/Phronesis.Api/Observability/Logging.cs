using System.Text.RegularExpressions;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Compact;
using Phronesis.Api.Authorization;

namespace Phronesis.Api.Observability;

/// <summary>
/// Replaces the value of any log property whose name suggests a secret or personal data, including inside
/// destructured objects. Request and response bodies are never logged in the first place.
/// </summary>
internal sealed partial class RedactionEnricher : ILogEventEnricher
{
    private static readonly ScalarValue Redacted = new("[redacted]");

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var (name, value) in logEvent.Properties.ToList())
        {
            var cleaned = Sensitive().IsMatch(name) ? Redacted : Clean(value);
            if (!ReferenceEquals(cleaned, value))
            {
                logEvent.AddOrUpdateProperty(new LogEventProperty(name, cleaned));
            }
        }
    }

    private static LogEventPropertyValue Clean(LogEventPropertyValue value) => value switch
    {
        StructureValue s when s.Properties.Any(p => Sensitive().IsMatch(p.Name) || !ReferenceEquals(Clean(p.Value), p.Value)) =>
            new StructureValue(s.Properties.Select(p => new LogEventProperty(p.Name, Sensitive().IsMatch(p.Name) ? Redacted : Clean(p.Value))), s.TypeTag),
        SequenceValue q when q.Elements.Any(e => !ReferenceEquals(Clean(e), e)) =>
            new SequenceValue(q.Elements.Select(Clean)),
        _ => value,
    };

    [GeneratedRegex("password|secret|token|authorization|cookie|apikey|api_key|signingkey|connectionstring|otp|pin$|email|phone|msisdn|nationalid|idnumber",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex Sensitive();
}

internal static class LoggingSetup
{
    /// <summary>
    /// Serilog with structured JSON (compact CLEF) outside Development and readable text locally.
    /// Levels and sinks can be overridden from the <c>Serilog</c> configuration section.
    /// </summary>
    public static IServiceCollection AddPhronesisLogging(this IServiceCollection services, IHostEnvironment environment) =>
        services.AddSerilog((sp, logger) =>
        {
            logger
                .ReadFrom.Configuration(sp.GetRequiredService<IConfiguration>())
                .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
                .MinimumLevel.Override("Hangfire", LogEventLevel.Information)
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Service", "phronesis-api")
                .Enrich.WithProperty("Environment", environment.EnvironmentName)
                .Enrich.With<RedactionEnricher>();

            if (environment.IsDevelopment())
            {
                logger.WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj} {CorrelationId}{NewLine}{Exception}");
            }
            else
            {
                logger.WriteTo.Console(new RenderedCompactJsonFormatter());
            }
        }, writeToProviders: true);

    /// <summary>One line per request: method, route, status, duration and the account's ID. No query strings, headers or bodies.</summary>
    public static WebApplication UsePhronesisRequestLogging(this WebApplication app)
    {
        app.UseSerilogRequestLogging(o =>
        {
            o.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0} ms";
            // Who was refused matters as much as what: a 403 can be traced to an account, never to a name or address.
            o.EnrichDiagnosticContext = (log, ctx) =>
            {
                if (ctx.User.FindFirst(ClaimNames.Subject)?.Value is { } userId)
                {
                    log.Set("UserId", userId);
                }
            };
            o.GetLevel = (ctx, _, ex) => ex is not null || ctx.Response.StatusCode >= 500
                ? LogEventLevel.Error
                : ctx.Request.Path.StartsWithSegments("/health") ? LogEventLevel.Verbose : LogEventLevel.Information;
        });
        return app;
    }
}
