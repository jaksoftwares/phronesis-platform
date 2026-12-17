using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Phronesis.Api.Authorization;
using Phronesis.Api.Observability;
using Phronesis.Shared;

namespace Phronesis.Api.Security;

public sealed class CorsSettings : IValidatableObject
{
    public const string Section = "Cors";

    /// <summary>Exact origins of the web app (e.g. https://phronesishomeschool.com). No wildcards: the refresh cookie needs credentials.</summary>
    public string[] AllowedOrigins { get; init; } = [];

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        foreach (var origin in AllowedOrigins)
        {
            if (origin.Contains('*', StringComparison.Ordinal)
                || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
                || uri.AbsolutePath != "/" || origin.EndsWith('/'))
            {
                yield return new ValidationResult($"CORS origin '{origin}' must be an exact scheme://host[:port] with no wildcard or path.");
            }
        }
    }
}

public sealed class NetworkSettings
{
    public const string Section = "Network";

    /// <summary>Proxies (Caddy) whose X-Forwarded-For is trusted, as IPs or CIDR ranges.</summary>
    public string[] TrustedProxies { get; init; } = [];
}

/// <summary>Limits for the sign-in endpoints (<c>RateLimits</c>). Defaults suit production.</summary>
public sealed class RateLimitSettings
{
    public const string Section = "RateLimits";

    /// <summary>Sign-in, registration, password reset and verification requests per minute per IP.</summary>
    [Range(1, 100_000)]
    public int AuthPerMinute { get; init; } = 10;

    /// <summary>Backstop for every request, per IP. The web server passes on its visitor's address, so they don't share one allowance.</summary>
    [Range(1, 1_000_000)]
    public int GlobalPerMinute { get; init; } = 300;

    /// <summary>Session refreshes and sign-outs per minute per IP (several tabs refresh on load).</summary>
    [Range(1, 100_000)]
    public int SessionPerMinute { get; init; } = 30;

    /// <summary>Store paper links issued and opened per 10 minutes, per user (per IP when signed out).</summary>
    [Range(1, 100_000)]
    public int StoreFilesPerTenMinutes { get; init; } = 30;
}

/// <summary>Named rate-limit policies. Endpoints opt in with <c>.RequireRateLimiting(RateLimits.Auth)</c>.</summary>
public static class RateLimits
{
    /// <summary>Login, register, password reset, verification resend: per IP.</summary>
    public const string Auth = "auth";

    /// <summary>Session refresh and sign-out: per IP.</summary>
    public const string Session = "session";

    /// <summary>Manual payment submissions: per user.</summary>
    public const string Payments = "payments";

    /// <summary>File uploads: per user.</summary>
    public const string Uploads = "uploads";

    /// <summary>Search and public catalogue queries: per IP.</summary>
    public const string Search = "search";

    /// <summary>Links to store papers (previews and bought copies) and opening them: per user, or per IP when signed out.</summary>
    public const string StoreFiles = "store-files";
}

internal static class EdgeSecurity
{
    public const string CorsPolicy = "web";

    public static IServiceCollection AddEdgeSecurity(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CorsSettings>().BindConfiguration(CorsSettings.Section).ValidateDataAnnotations().ValidateOnStart();
        var origins = configuration.GetSection(CorsSettings.Section).Get<CorsSettings>()?.AllowedOrigins ?? [];
        services.AddCors(o => o.AddPolicy(CorsPolicy, p => p
            .WithOrigins(origins)
            .AllowCredentials()
            .WithMethods("GET", "POST", "PUT", "PATCH", "DELETE")
            .WithHeaders("Authorization", "Content-Type", "Idempotency-Key", "If-Match", CorrelationIdMiddleware.Header)
            // Content-Disposition carries the name of downloaded files (curriculum spreadsheets).
            .WithExposedHeaders(CorrelationIdMiddleware.Header, "ETag", "Retry-After", "Location", "Content-Disposition")
            .SetPreflightMaxAge(TimeSpan.FromHours(1))));

        var proxies = configuration.GetSection(NetworkSettings.Section).Get<NetworkSettings>()?.TrustedProxies ?? [];
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.ForwardLimit = 1;
            o.KnownProxies.Clear();
            o.KnownIPNetworks.Clear();
            foreach (var proxy in proxies)
            {
                if (proxy.Contains('/', StringComparison.Ordinal))
                {
                    o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(proxy));
                }
                else
                {
                    o.KnownProxies.Add(IPAddress.Parse(proxy));
                }
            }
        });

        services.AddOptions<RateLimitSettings>().BindConfiguration(RateLimitSettings.Section).ValidateDataAnnotations().ValidateOnStart();
        var limits = configuration.GetSection(RateLimitSettings.Section).Get<RateLimitSettings>() ?? new RateLimitSettings();

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = async (ctx, ct) =>
            {
                if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    ctx.HttpContext.Response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                await ctx.HttpContext.RequestServices.GetRequiredService<IProblemDetailsService>().WriteAsync(new ProblemDetailsContext
                {
                    HttpContext = ctx.HttpContext,
                    ProblemDetails = new ProblemDetails
                    {
                        Status = StatusCodes.Status429TooManyRequests,
                        Title = "Too many requests. Please wait and try again.",
                        Extensions = { ["code"] = ErrorCodes.RateLimited },
                    },
                });
            };

            // Backstop for every request, per client IP.
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                RateLimitPartition.GetFixedWindowLimiter(ClientIp(ctx), _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = limits.GlobalPerMinute,
                    Window = TimeSpan.FromMinutes(1),
                }));

            o.AddPolicy(RateLimits.Auth, ctx => Fixed(ClientIp(ctx), limits.AuthPerMinute, TimeSpan.FromMinutes(1)));
            o.AddPolicy(RateLimits.Session, ctx => Fixed(ClientIp(ctx), limits.SessionPerMinute, TimeSpan.FromMinutes(1)));
            o.AddPolicy(RateLimits.Search, ctx => Fixed(ClientIp(ctx), 60, TimeSpan.FromMinutes(1)));
            o.AddPolicy(RateLimits.Payments, ctx => Fixed(UserOrIp(ctx), 5, TimeSpan.FromMinutes(10)));
            o.AddPolicy(RateLimits.Uploads, ctx => Fixed(UserOrIp(ctx), 30, TimeSpan.FromMinutes(10)));
            o.AddPolicy(RateLimits.StoreFiles, ctx => Fixed(UserOrIp(ctx), limits.StoreFilesPerTenMinutes, TimeSpan.FromMinutes(10)));
        });

        return services;
    }

    private static RateLimitPartition<string> Fixed(string key, int permits, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window });

    private static string ClientIp(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static string UserOrIp(HttpContext ctx) =>
        ctx.User.FindFirstValue(ClaimNames.Subject) is { } sub ? "user:" + sub : "ip:" + ClientIp(ctx);

    /// <summary>
    /// Headers for API responses. The API serves JSON only, so its CSP denies everything; the developer
    /// API reference and the jobs dashboard (HTML) get a CSP that allows their own scripts and styles.
    /// </summary>
    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            ctx.Response.OnStarting(() =>
            {
                var h = ctx.Response.Headers;
                h.XContentTypeOptions = "nosniff";
                h.XFrameOptions = "DENY";
                h["Referrer-Policy"] = "no-referrer";
                h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
                h["Cross-Origin-Opener-Policy"] = "same-origin";
                h["Cross-Origin-Resource-Policy"] = "same-site";
                var path = ctx.Request.Path;

                // Answers are private unless an endpoint says otherwise: no browser or proxy keeps a copy.
                if (path.StartsWithSegments("/api") && h.CacheControl.Count == 0)
                {
                    h.CacheControl = "no-store";
                }

                h.ContentSecurityPolicy = path.StartsWithSegments("/scalar") || path.StartsWithSegments("/admin/jobs")
                    ? "default-src 'self'; script-src 'self' 'unsafe-inline' https://cdn.jsdelivr.net; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com https://cdn.jsdelivr.net; font-src 'self' https://fonts.gstatic.com data:; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'"
                    : "default-src 'none'; frame-ancestors 'none'";
                return Task.CompletedTask;
            });
            await next();
        });
}
