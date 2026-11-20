using System.Reflection;

namespace Phronesis.Api.Endpoints;

/// <summary>
/// A module's endpoints. Implementations live in <c>Endpoints/&lt;Module&gt;/</c>, map onto the versioned
/// <c>/api/v1</c> group, stay thin (bind → send command/query → map result) and declare a policy on every endpoint.
/// </summary>
public interface IEndpointModule
{
    void MapEndpoints(IEndpointRouteBuilder api);
}

internal static class EndpointModules
{
    public const string V1Prefix = "/api/v1";

    public static IServiceCollection AddEndpointModules(this IServiceCollection services, Assembly assembly)
    {
        var modules = assembly.DefinedTypes.Where(t =>
            t is { IsAbstract: false, IsInterface: false } && t.IsAssignableTo(typeof(IEndpointModule)));
        foreach (var module in modules)
        {
            services.AddSingleton(typeof(IEndpointModule), module);
        }

        return services;
    }

    public static IEndpointRouteBuilder MapEndpointModules(this IEndpointRouteBuilder app)
    {
        var v1 = app.MapGroup(V1Prefix);
        foreach (var module in app.ServiceProvider.GetServices<IEndpointModule>())
        {
            module.MapEndpoints(v1);
        }

        return app;
    }
}
