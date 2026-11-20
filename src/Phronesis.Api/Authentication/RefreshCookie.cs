using Microsoft.Extensions.Options;
using Phronesis.Api.Endpoints;
using Phronesis.Api.Security;

namespace Phronesis.Api.Authentication;

/// <summary>
/// The refresh token's only home in the browser: <c>HttpOnly</c> (no script can read it), <c>Secure</c>,
/// <c>SameSite=Lax</c>, and sent only to the auth endpoints (ADR 0007).
/// </summary>
internal static class RefreshCookie
{
    /// <summary>The <c>__Secure-</c> prefix makes browsers refuse the cookie unless it is set over HTTPS with Secure.</summary>
    public const string Name = "__Secure-phronesis_session";

    public const string Path = EndpointModules.V1Prefix + "/auth";

    public static string? Read(HttpRequest request) => request.Cookies[Name];

    public static void Write(HttpResponse response, string token, DateTimeOffset expires) =>
        response.Cookies.Append(Name, token, Options(expires));

    public static void Clear(HttpResponse response) =>
        response.Cookies.Delete(Name, Options(DateTimeOffset.UnixEpoch));

    private static CookieOptions Options(DateTimeOffset expires) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = Path,
        Expires = expires,
        IsEssential = true,
    };
}

/// <summary>
/// Cookie-authenticated endpoints (refresh, sign-out) accept requests only from the web app's own origins.
/// Together with SameSite=Lax and the CORS policy this blocks cross-site request forgery, including from
/// sibling subdomains that count as "same site".
/// </summary>
internal sealed class TrustedOriginFilter(IOptions<CorsSettings> cors) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var origin = context.HttpContext.Request.Headers.Origin.ToString();
        if (origin.Length == 0 || !cors.Value.AllowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase))
        {
            return TypedResults.Problem(
                title: "This request must come from the Phronesis web app.",
                statusCode: StatusCodes.Status403Forbidden,
                extensions: new Dictionary<string, object?> { ["code"] = UntrustedOriginCode });
        }

        return await next(context);
    }

    public const string UntrustedOriginCode = "auth.untrusted_origin";
}

internal static class TrustedOriginExtensions
{
    public static TBuilder RequireTrustedOrigin<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter<TBuilder, TrustedOriginFilter>();
}
