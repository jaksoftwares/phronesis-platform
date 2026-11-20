using Microsoft.OpenApi;
using Scalar.AspNetCore;

namespace Phronesis.Api.OpenApi;

internal static class OpenApiSetup
{
    public const string DocumentName = "v1";

    public static IServiceCollection AddPhronesisOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(DocumentName, o => o.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo
            {
                Title = "Phronesis Homeschool API",
                Version = "v1",
                Description = "Errors are RFC 9457 ProblemDetails with a stable `code` and `traceId`. "
                    + "Collections are returned as `{ data, meta: { pagination } }`.",
            };
            document.Servers?.Clear();
            return Task.CompletedTask;
        }));
        return services;
    }

    /// <summary>
    /// Serves <c>/openapi/v1.json</c> and the Scalar reference when <c>Api:ExposeDocs</c> is true
    /// (Development and Staging). The committed <c>docs/api/openapi.v1.json</c> is the contract the web client is generated from.
    /// </summary>
    public static WebApplication MapPhronesisOpenApi(this WebApplication app)
    {
        if (!app.Configuration.GetValue("Api:ExposeDocs", false))
        {
            return app;
        }

        app.MapOpenApi().AllowAnonymous().ExcludeFromDescription();
        app.MapScalarApiReference(o => o.WithTitle("Phronesis Homeschool API")).AllowAnonymous().ExcludeFromDescription();
        return app;
    }
}
