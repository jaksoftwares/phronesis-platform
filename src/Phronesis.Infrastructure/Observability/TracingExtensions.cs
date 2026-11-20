using Npgsql;
using OpenTelemetry.Trace;

namespace Phronesis.Infrastructure.Observability;

/// <summary>Keeps database client types out of the API layer while still tracing SQL commands.</summary>
public static class TracingExtensions
{
    public static TracerProviderBuilder AddPersistenceInstrumentation(this TracerProviderBuilder builder) =>
        builder.AddNpgsql();
}
