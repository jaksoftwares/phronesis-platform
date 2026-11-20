using Phronesis.Api.Authentication;
using Phronesis.Api.Authorization;
using Phronesis.Api.Endpoints;
using Phronesis.Api.Errors;
using Phronesis.Api.Http;
using Phronesis.Api.OpenApi;
using Phronesis.Application;
using Phronesis.Application.Abstractions;
using Phronesis.Infrastructure;
using Phronesis.Infrastructure.Cli;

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

builder.Services.AddHealthChecks();

var app = builder.Build();

if (MaintenanceCommands.IsCommand(args))
{
    return await MaintenanceCommands.RunAsync(app, args);
}

app.UseExceptionHandler();
app.UseStatusCodePages();

app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health/live").AllowAnonymous();
app.MapPhronesisOpenApi();
app.MapEndpointModules();

await app.RunAsync();
return 0;

/// <summary>Entry point; partial so integration tests can reference it.</summary>
public partial class Program;
