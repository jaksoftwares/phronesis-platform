using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Api.Security;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Identity;
using Phronesis.Domain.Common;

namespace Phronesis.Api.Endpoints.Identity;

public sealed record MfaVerifyRequest(string ChallengeToken, string Code);

public sealed record MfaChallengeRequest(string ChallengeToken);

public sealed record MfaCodeRequest(string Code);

public sealed record MfaSetupRequest(string CurrentPassword);

/// <summary>Sign-in completed by setting up two-step verification: the access token and the recovery codes (shown once).</summary>
public sealed record EnrolledSignInResponse(string AccessToken, DateTimeOffset ExpiresAt, IReadOnlyList<string> RecoveryCodes);

internal sealed class MfaEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        // ----- the second step of signing in (no session yet; the challenge token is the credential) -----
        var signIn = api.MapGroup("/auth/mfa").WithTags("Authentication").StaysOpenDuringMaintenance().AllowAnonymous().RequireRateLimiting(RateLimits.Auth);

        signIn.MapPost("/verify", async (MfaVerifyRequest body, HttpResponse response, ICommandHandler<VerifyMfaChallenge, AuthOutcome> handler, CancellationToken ct) =>
                AuthEndpoints.Respond(await handler.Handle(new VerifyMfaChallenge(body.ChallengeToken, body.Code), ct), response, clearCookieOnRefusal: false))
            .WithName("VerifyMfa")
            .WithSummary("Finish signing in with a code from the authenticator app, or a recovery code")
            .Produces<AccessTokenResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        signIn.MapPost("/setup", async (MfaChallengeRequest body, ICommandHandler<StartMfaSetUpDuringSignIn, MfaOutcome<MfaSetupResponse>> handler, CancellationToken ct) =>
                Unwrap(await handler.Handle(new StartMfaSetUpDuringSignIn(body.ChallengeToken), ct)))
            .WithName("StartMfaSetUpDuringSignIn")
            .WithSummary("Staff: begin setting up an authenticator app as part of signing in")
            .Produces<MfaSetupResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        signIn.MapPost("/setup/confirm", async (MfaVerifyRequest body, HttpResponse response, ICommandHandler<ConfirmMfaSetUpDuringSignIn, MfaOutcome<EnrolledSignIn>> handler, CancellationToken ct) =>
            {
                var result = await handler.Handle(new ConfirmMfaSetUpDuringSignIn(body.ChallengeToken, body.Code), ct);
                if (result.IsFailure)
                {
                    return result.ToProblem();
                }

                if (result.Value.Refusal is { } refusal)
                {
                    return Result.Failure(refusal).ToProblem();
                }

                var enrolled = result.Value.Value!;
                AuthEndpoints.Grant(enrolled.Session, response);
                return TypedResults.Ok(new EnrolledSignInResponse(enrolled.Session.AccessToken, enrolled.Session.AccessTokenExpiresAt, enrolled.RecoveryCodes));
            })
            .WithName("ConfirmMfaSetUpDuringSignIn")
            .WithSummary("Staff: confirm the authenticator app with a code; completes sign-in and returns recovery codes once")
            .Produces<EnrolledSignInResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        // ----- signed in: account settings -----
        var me = api.MapGroup("/me/mfa").WithTags("Account").RequireAuthorization(Policies.Authenticated);

        me.MapGet("/", async (IQueryHandler<GetMfaStatus, MfaStatusResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMfaStatus(), ct)).ToOk())
            .WithName("GetMfaStatus")
            .WithSummary("Whether two-step verification is on, recovery codes left, and whether it is required")
            .Produces<MfaStatusResponse>();

        me.MapPost("/setup", async (MfaSetupRequest body, ICommandHandler<StartMfaSetUp, MfaOutcome<MfaSetupResponse>> handler, CancellationToken ct) =>
                Unwrap(await handler.Handle(new StartMfaSetUp(body.CurrentPassword), ct)))
            .RequireRateLimiting(RateLimits.Auth)
            .WithName("StartMfaSetUp")
            .WithSummary("Begin setting up an authenticator app (asks for the password again)")
            .Produces<MfaSetupResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        me.MapPost("/setup/confirm", async (MfaCodeRequest body, ICommandHandler<ConfirmMfaSetUp, MfaOutcome<RecoveryCodesResponse>> handler, CancellationToken ct) =>
                Unwrap(await handler.Handle(new ConfirmMfaSetUp(body.Code), ct)))
            .RequireRateLimiting(RateLimits.Auth)
            .WithName("ConfirmMfaSetUp")
            .WithSummary("Turn two-step verification on with a code from the app; returns recovery codes once")
            .Produces<RecoveryCodesResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        me.MapPost("/recovery-codes", async (MfaCodeRequest body, ICommandHandler<RegenerateRecoveryCodes, MfaOutcome<RecoveryCodesResponse>> handler, CancellationToken ct) =>
                Unwrap(await handler.Handle(new RegenerateRecoveryCodes(body.Code), ct)))
            .RequireRateLimiting(RateLimits.Auth)
            .WithName("RegenerateRecoveryCodes")
            .WithSummary("Replace the recovery codes (the old ones stop working); returns the new ones once")
            .Produces<RecoveryCodesResponse>()
            .ProducesValidationProblem();

        me.MapPost("/disable", async (MfaCodeRequest body, ICommandHandler<DisableMfa, MfaOutcome<MfaStatusResponse>> handler, CancellationToken ct) =>
                Unwrap(await handler.Handle(new DisableMfa(body.Code), ct)))
            .RequireRateLimiting(RateLimits.Auth)
            .WithName("DisableMfa")
            .WithSummary("Turn two-step verification off (not allowed for staff)")
            .Produces<MfaStatusResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden);
    }

    private static IResult Unwrap<T>(Result<MfaOutcome<T>> result)
        where T : class
    {
        if (result.IsFailure)
        {
            return result.ToProblem();
        }

        return result.Value.Refusal is { } refusal ? Result.Failure(refusal).ToProblem() : TypedResults.Ok(result.Value.Value);
    }
}
