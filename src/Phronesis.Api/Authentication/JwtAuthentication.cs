using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Phronesis.Api.Authorization;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Identity;

namespace Phronesis.Api.Authentication;

/// <summary>Access-token settings (<c>Auth:Jwt</c>).</summary>
public sealed class JwtOptions
{
    public const string Section = "Auth:Jwt";

    [Required]
    public string Issuer { get; init; } = string.Empty;

    [Required]
    public string Audience { get; init; } = string.Empty;

    /// <summary>HMAC-SHA256 key, at least 32 bytes. Supplied by user-secrets or the environment, never committed.</summary>
    [Required]
    [MinLength(32)]
    public string SigningKey { get; init; } = string.Empty;

    /// <summary>Access-token lifetime (ADR 0007: about 10 minutes). The browser refreshes before it runs out.</summary>
    [Range(1, 60)]
    public int AccessTokenMinutes { get; init; } = 10;
}

/// <summary>Issues access tokens: <c>sub</c>, <c>sid</c> (session), one <c>role</c> and one <c>perm</c> claim per grant.</summary>
internal sealed class JwtAccessTokenIssuer(IOptions<JwtOptions> options, IClock clock) : IAccessTokenIssuer
{
    private static readonly JsonWebTokenHandler Handler = new();

    public AccessToken Issue(Guid userId, Guid sessionId, AccessGrants grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        var o = options.Value;
        var now = clock.UtcNow;
        var expires = now.AddMinutes(o.AccessTokenMinutes);

        var claims = new List<Claim>
        {
            new(ClaimNames.Subject, userId.ToString()),
            new(ClaimNames.Session, sessionId.ToString()),
            new(JwtRegisteredClaimNames.Jti, Guid.CreateVersion7().ToString()),
        };
        claims.AddRange(grants.Roles.Select(r => new Claim(ClaimNames.Role, r)));
        claims.AddRange(grants.Permissions.Select(p => new Claim(ClaimNames.Permission, p)));

        var token = Handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = o.Issuer,
            Audience = o.Audience,
            Subject = new ClaimsIdentity(claims),
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            SigningCredentials = new SigningCredentials(JwtAuthentication.Key(o), SecurityAlgorithms.HmacSha256),
        });
        return new AccessToken(token, expires);
    }
}

internal static class JwtAuthentication
{
    public static SymmetricSecurityKey Key(JwtOptions options) => new(Encoding.UTF8.GetBytes(options.SigningKey));

    public static IServiceCollection AddPhronesisAuthentication(this IServiceCollection services)
    {
        services.AddOptions<JwtOptions>()
            .BindConfiguration(JwtOptions.Section)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddScoped<IAccessTokenIssuer, JwtAccessTokenIssuer>();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<JwtOptions>, IClock>((bearer, jwt, clock) =>
            {
                var o = jwt.Value;
                var skew = TimeSpan.FromSeconds(30);
                bearer.MapInboundClaims = false;
                bearer.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = o.Issuer,
                    ValidAudience = o.Audience,
                    IssuerSigningKey = Key(o),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    NameClaimType = ClaimNames.Subject,
                    RoleClaimType = ClaimNames.Role,
                    ClockSkew = skew,
                    RequireExpirationTime = true,
                    // Lifetimes are judged by the application clock, the same one that issued them.
                    LifetimeValidator = (notBefore, expires, _, _) =>
                    {
                        var now = clock.UtcNow.UtcDateTime;
                        return expires is { } exp && exp > now - skew && (notBefore is not { } nbf || nbf <= now + skew);
                    },
                };
                bearer.Events = new JwtBearerEvents { OnTokenValidated = RejectEndedSessions };
            });

        return services;
    }

    /// <summary>
    /// A valid signature is not enough: the session must still be active, so signing out, suspension or a
    /// detected token theft stop the access token at once rather than when it expires.
    /// </summary>
    private static async Task RejectEndedSessions(TokenValidatedContext context)
    {
        var sid = context.Principal?.FindFirstValue(ClaimNames.Session);
        if (!Guid.TryParse(sid, out var sessionId))
        {
            context.Fail("The token has no session.");
            return;
        }

        var sessions = context.HttpContext.RequestServices.GetRequiredService<ISessionStatusCache>();
        if (!await sessions.IsActiveAsync(sessionId, context.HttpContext.RequestAborted))
        {
            context.Fail("The session has ended.");
        }
    }
}
