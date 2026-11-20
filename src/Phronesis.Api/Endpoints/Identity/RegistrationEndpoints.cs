using Phronesis.Api.Errors;
using Phronesis.Api.Security;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Features;
using Phronesis.Application.Identity;
using Phronesis.Domain.Common;

namespace Phronesis.Api.Endpoints.Identity;

public sealed record VerifyEmailRequest(string Token);

public sealed record ResendVerificationRequest(string Email);

internal sealed class RegistrationEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var auth = api.MapGroup("/auth").WithTags("Authentication");

        // Released with the learner and guardian module (feature "registration"); 404 until then.
        auth.MapPost("/register", async (Register body, ICommandHandler<Register, RegistrationResponse> handler, CancellationToken ct) =>
            {
                var result = await handler.Handle(body, ct);
                return result.IsSuccess ? Results.Accepted(value: result.Value) : result.ToProblem();
            })
            .RequireFeature(Features.Registration)
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Auth)
            .WithName("Register")
            .WithSummary("Create a learner or guardian account; a confirmation link is emailed")
            .Produces<RegistrationResponse>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        auth.MapPost("/verify-email", async (VerifyEmailRequest body, ICommandHandler<VerifyEmail, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new VerifyEmail(body.Token), ct)).ToNoContent())
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Auth)
            .WithName("VerifyEmail")
            .WithSummary("Confirm an email address with the emailed link's token")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        auth.MapPost("/verify-email/resend", async (ResendVerificationRequest body, ICommandHandler<ResendVerification, Unit> handler, CancellationToken ct) =>
            {
                var result = await handler.Handle(new ResendVerification(body.Email), ct);
                return result.IsSuccess ? Results.Accepted() : result.ToProblem();
            })
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Auth)
            .WithName("ResendVerification")
            .WithSummary("Email a new confirmation link (same answer whether or not the address has an account)")
            .Produces(StatusCodes.Status202Accepted);
    }
}
