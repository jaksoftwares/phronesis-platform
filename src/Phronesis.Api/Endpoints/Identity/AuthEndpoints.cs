using Microsoft.AspNetCore.Mvc;
using Phronesis.Api.Authentication;
using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Api.Security;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Identity;
using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;

namespace Phronesis.Api.Endpoints.Identity;

public sealed record SignInRequest(string Email, string Password);

/// <summary>The access token, to be kept in memory only. The refresh token is set as an HttpOnly cookie.</summary>
public sealed record AccessTokenResponse(string AccessToken, DateTimeOffset ExpiresAt);

/// <summary>
/// The password was right and a second step is needed (202): <c>Verify</c> = enter a code from the
/// authenticator app; <c>Enrol</c> = a staff account must set up two-step verification first.
/// </summary>
public sealed record MfaChallengeResponse(string ChallengeToken, MfaChallengePurpose Purpose, DateTimeOffset ExpiresAt);

internal sealed class AuthEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var auth = api.MapGroup("/auth").WithTags("Authentication").StaysOpenDuringMaintenance();

        auth.MapPost("/sign-in", async (SignInRequest body, HttpResponse response, ICommandHandler<SignIn, AuthOutcome> handler, CancellationToken ct) =>
                Respond(await handler.Handle(new SignIn(body.Email, body.Password), ct), response, clearCookieOnRefusal: false))
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Auth)
            .WithName("SignIn")
            .WithSummary("Sign in with email and password; sets the session cookie")
            .Produces<AccessTokenResponse>()
            .Produces<MfaChallengeResponse>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

        auth.MapPost("/refresh", async (HttpRequest request, HttpResponse response, ICommandHandler<RefreshSession, AuthOutcome> handler, CancellationToken ct) =>
                Respond(await handler.Handle(new RefreshSession(RefreshCookie.Read(request)), ct), response, clearCookieOnRefusal: true))
            .AllowAnonymous()
            .RequireTrustedOrigin()
            .RequireRateLimiting(RateLimits.Session)
            .WithName("RefreshSession")
            .WithSummary("Exchange the session cookie for a new access token (the cookie is replaced)")
            .Produces<AccessTokenResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        auth.MapPost("/sign-out", async (HttpRequest request, HttpResponse response, ICommandHandler<SignOut, Unit> handler, CancellationToken ct) =>
            {
                var result = await handler.Handle(new SignOut(RefreshCookie.Read(request)), ct);
                RefreshCookie.Clear(response);
                return result.IsSuccess ? Results.NoContent() : result.ToProblem();
            })
            .AllowAnonymous()
            .RequireTrustedOrigin()
            .RequireRateLimiting(RateLimits.Session)
            .WithName("SignOut")
            .WithSummary("End this device's session and clear the cookie")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        auth.MapGet("/me", async (IQueryHandler<GetMe, MeResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMe(), ct)).ToOk())
            .RequireAuthorization(Policies.Authenticated)
            .WithName("GetMe")
            .WithSummary("The signed-in person, their roles, permissions and the surfaces they may use")
            .Produces<MeResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);
    }

    /// <param name="clearCookieOnRefusal">
    /// True for refresh: a dead session's cookie is removed. False for sign-in: a failed attempt must not
    /// disturb a session the browser already has.
    /// </param>
    internal static IResult Respond(Result<AuthOutcome> result, HttpResponse response, bool clearCookieOnRefusal)
    {
        if (result.IsFailure)
        {
            return result.ToProblem();
        }

        // Sign-in and session responses must never be stored by a browser or proxy.
        response.Headers.CacheControl = "no-store";

        var outcome = result.Value;
        if (outcome.Refusal is { } refusal)
        {
            if (clearCookieOnRefusal && refusal != AuthErrors.RefreshSuperseded)
            {
                RefreshCookie.Clear(response);
            }

            return Result.Failure(refusal).ToProblem();
        }

        if (outcome.Challenge is { } challenge)
        {
            return TypedResults.Accepted((string?)null, new MfaChallengeResponse(challenge.Token, challenge.Purpose, challenge.ExpiresAt));
        }

        return Grant(outcome.Session!, response);
    }

    /// <summary>Sets the session cookie and returns the access token.</summary>
    internal static IResult Grant(IssuedSession session, HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        RefreshCookie.Write(response, session.RefreshToken, session.RefreshTokenExpiresAt);
        return TypedResults.Ok(new AccessTokenResponse(session.AccessToken, session.AccessTokenExpiresAt));
    }
}
