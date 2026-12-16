using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Phronesis.Api.Authentication;
using Phronesis.Api.Authorization;
using Phronesis.Api.Endpoints;
using Phronesis.Api.Errors;
using Phronesis.Api.Http;
using Phronesis.Api.Observability;
using Phronesis.Api.OpenApi;
using Phronesis.Api.Security;
using Phronesis.Application;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Infrastructure;
using Phronesis.Infrastructure.Cli;
using Phronesis.Infrastructure.Health;
using Phronesis.Infrastructure.Jobs;

var builder = WebApplication.CreateBuilder(args);

ProductionGuards.Verify(builder.Configuration, builder.Environment);

builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false);

// Serilog is the only console writer; Sentry (when configured) adds its own provider after this.
builder.Logging.ClearProviders();
builder.AddPhronesisTelemetry();

builder.Services
    .AddPhronesisLogging(builder.Environment)
    .AddApplication()
    .AddInfrastructure(builder.Configuration)
    .AddHttpContextAccessor()
    .AddScoped<ICurrentUser, HttpCurrentUser>()
    .AddSingleton<Phronesis.Application.Content.IFileLinkSigner, Phronesis.Api.Authentication.HmacFileLinkSigner>()
    .AddScoped<IRequestContext, HttpRequestContext>()
    .AddPhronesisProblemDetails()
    .AddEdgeSecurity(builder.Configuration)
    .AddPhronesisAuthentication()
    .AddPhronesisAuthorization()
    .AddPhronesisOpenApi()
    .AddEndpointModules(typeof(Program).Assembly)
    // Enums travel as their names ("Suspended", not 2): readable, and stable if members are reordered.
    .ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();

if (MaintenanceCommands.IsCommand(args))
{
    return await MaintenanceCommands.RunAsync(app, args);
}

// Order matters: see target architecture §4.2 (request flow).
app.UseForwardedHeaders();
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseSecurityHeaders();
app.UsePhronesisRequestLogging();
app.UseExceptionHandler();
app.UseStatusCodePages();
if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseCors(EdgeSecurity.CorsPolicy);
app.UseFeatureGate();
app.UseAuthentication();
app.UseMaintenanceGate();
app.UseRateLimiter();
app.UseAuthorization();

// Liveness: the process is up (no dependencies). Readiness: PostgreSQL, storage and jobs are usable.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous().DisableRateLimiting().StaysOpenDuringMaintenance();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains(HealthTags.Ready) }).AllowAnonymous().DisableRateLimiting().StaysOpenDuringMaintenance();

app.MapJobsDashboard().RequirePermission(Permissions.Admin.Jobs);
app.MapPhronesisOpenApi();
app.MapEndpointModules();

await app.RunAsync();
return 0;

/// <summary>Entry point; partial so integration tests can reference it.</summary>
public partial class Program;
