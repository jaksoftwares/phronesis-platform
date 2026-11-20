using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Phronesis.Api.Authentication;
using Phronesis.Api.Authorization;
using Phronesis.Api.Endpoints;
using Phronesis.Api.Errors;
using Phronesis.Api.Http;
using Phronesis.Api.OpenApi;
using Phronesis.Application;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Infrastructure;
using Phronesis.Infrastructure.Cli;
using Phronesis.Infrastructure.Health;
using Phronesis.Infrastructure.Jobs;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddApplication()
    .AddInfrastructure(builder.Configuration)
    .AddHttpContextAccessor()
    .AddScoped<ICurrentUser, HttpCurrentUser>()
    .AddScoped<IRequestContext, HttpRequestContext>()
    .AddPhronesisProblemDetails()
    .AddPhronesisAuthentication()
    .AddPhronesisAuthorization()
    .AddPhronesisOpenApi()
    .AddEndpointModules(typeof(Program).Assembly);

var app = builder.Build();

if (MaintenanceCommands.IsCommand(args))
{
    return await MaintenanceCommands.RunAsync(app, args);
}

app.UseExceptionHandler();
app.UseStatusCodePages();

app.UseAuthentication();
app.UseAuthorization();

// Liveness: the process is up (no dependencies). Readiness: PostgreSQL, storage and jobs are usable.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains(HealthTags.Ready) }).AllowAnonymous();

app.MapJobsDashboard().RequirePermission(Permissions.Admin.Jobs);
app.MapPhronesisOpenApi();
app.MapEndpointModules();

await app.RunAsync();
return 0;

/// <summary>Entry point; partial so integration tests can reference it.</summary>
public partial class Program;
