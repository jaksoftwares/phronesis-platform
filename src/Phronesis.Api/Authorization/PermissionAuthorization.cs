using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Phronesis.Application.Authorization;

namespace Phronesis.Api.Authorization;

public static class ClaimNames
{
    public const string Subject = "sub";
    public const string Session = "sid";
    public const string Role = "role";
    public const string Permission = "perm";
}

/// <summary>Named policies. Every endpoint uses one of these or <see cref="EndpointAuthorization.RequirePermission"/>.</summary>
public static class Policies
{
    /// <summary>Any signed-in user. For endpoints about the caller themselves (e.g. <c>/auth/me</c>).</summary>
    public const string Authenticated = "authenticated";

    public const string PermissionPrefix = "perm:";
}

internal sealed record PermissionRequirement(string Permission) : IAuthorizationRequirement;

internal sealed class PermissionHandler : AuthorizationHandler<PermissionRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, PermissionRequirement requirement)
    {
        if (context.User.HasClaim(ClaimNames.Permission, requirement.Permission))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Resolves <c>perm:&lt;code&gt;</c> policies on demand and refuses any policy it does not know.
/// The legacy app let unknown policies fall through to a 403; here they are a startup/test failure
/// (<see cref="InvalidOperationException"/>), so a typo is caught before it ships.
/// </summary>
internal sealed class StrictPolicyProvider(IOptions<AuthorizationOptions> options) : IAuthorizationPolicyProvider
{
    private readonly DefaultAuthorizationPolicyProvider _named = new(options);
    private readonly ConcurrentDictionary<string, AuthorizationPolicy> _permissionPolicies = new(StringComparer.Ordinal);

    public Task<AuthorizationPolicy> GetDefaultPolicyAsync() => _named.GetDefaultPolicyAsync();

    public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() => _named.GetFallbackPolicyAsync();

    public async Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        if (policyName.StartsWith(Policies.PermissionPrefix, StringComparison.Ordinal))
        {
            var code = policyName[Policies.PermissionPrefix.Length..];
            if (!Permissions.IsKnown(code))
            {
                throw new InvalidOperationException($"Permission '{code}' is not in the permission catalogue.");
            }

            return _permissionPolicies.GetOrAdd(code, static c => new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .AddRequirements(new PermissionRequirement(c))
                .Build());
        }

        return await _named.GetPolicyAsync(policyName)
            ?? throw new InvalidOperationException($"Authorization policy '{policyName}' is not defined.");
    }
}

public static class EndpointAuthorization
{
    /// <summary>Requires the caller to hold <paramref name="permission"/> (a code from <see cref="Permissions"/>).</summary>
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, string permission)
        where TBuilder : IEndpointConventionBuilder =>
        builder.RequireAuthorization(Policies.PermissionPrefix + permission);

    public static IServiceCollection AddPhronesisAuthorization(this IServiceCollection services)
    {
        services.AddAuthorizationBuilder()
            // Deny by default: an endpoint with no metadata still requires sign-in,
            // and the endpoint-policy test fails the build until it declares a policy.
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddPolicy(Policies.Authenticated, p => p.RequireAuthenticatedUser());

        services.AddSingleton<IAuthorizationPolicyProvider, StrictPolicyProvider>();
        services.AddSingleton<IAuthorizationHandler, PermissionHandler>();
        return services;
    }
}
