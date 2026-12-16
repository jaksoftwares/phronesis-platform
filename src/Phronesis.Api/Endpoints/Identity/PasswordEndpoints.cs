using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Api.Security;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Identity;
using Phronesis.Domain.Common;

namespace Phronesis.Api.Endpoints.Identity;

public sealed record ForgotPasswordRequest(string Email);

public sealed record ResetPasswordRequest(string Token, string Password);

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

internal sealed class PasswordEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var password = api.MapGroup("/auth/password").WithTags("Authentication").StaysOpenDuringMaintenance();

        password.MapPost("/forgot", async (ForgotPasswordRequest body, ICommandHandler<RequestPasswordReset, Unit> handler, CancellationToken ct) =>
            {
                var result = await handler.Handle(new RequestPasswordReset(body.Email), ct);
                return result.IsSuccess ? Results.Accepted() : result.ToProblem();
            })
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Auth)
            .WithName("ForgotPassword")
            .WithSummary("Email a password-reset link (same answer whether or not the address has an account)")
            .Produces(StatusCodes.Status202Accepted);

        password.MapPost("/reset", async (ResetPasswordRequest body, ICommandHandler<ResetPassword, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new ResetPassword(body.Token, body.Password), ct)).ToNoContent())
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Auth)
            .WithName("ResetPassword")
            .WithSummary("Set a new password with the emailed link's token; signs out every session")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        api.MapPost("/me/password", async (ChangePasswordRequest body, ICommandHandler<ChangePassword, PasswordChangeOutcome> handler, CancellationToken ct) =>
            {
                var result = await handler.Handle(new ChangePassword(body.CurrentPassword, body.NewPassword), ct);
                if (result.IsFailure)
                {
                    return result.ToProblem();
                }

                return result.Value.Refusal is { } refusal ? Result.Failure(refusal).ToProblem() : Results.NoContent();
            })
            .RequireAuthorization(Policies.Authenticated)
            .RequireRateLimiting(RateLimits.Auth)
            .WithTags("Account")
            .WithName("ChangePassword")
            .WithSummary("Change your password; your other sessions are signed out")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden);
    }
}
