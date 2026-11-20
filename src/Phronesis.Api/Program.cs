// Phronesis Platform API.
// Phase 0: the legacy implementation has moved to /legacy (reference only).
// The API exposes only what is genuinely implemented. The foundation (PostgreSQL,
// auth, modules, readiness checks) is built in Phase 1 of docs/plan/implementation-plan.md.

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHealthChecks();

var app = builder.Build();

// Liveness: the process is running and serving requests.
app.MapHealthChecks("/health/live");

app.Run();

public partial class Program;
