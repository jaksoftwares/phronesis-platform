using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Api.Security;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Identity;
using Phronesis.Domain.Common;

namespace Phronesis.Api.Endpoints.Identity;

public sealed record UpdateProfileRequest(string DisplayName);

public sealed record ChangeEmailRequest(string NewEmail, string CurrentPassword);

public sealed record EmailChangeRequested(string Email);

public sealed record EmailLinkRequest(string Token);

/// <summary>The signed-in person's own account: profile, email address and devices.</summary>
internal sealed class AccountEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var me = api.MapGroup("/me").WithTags("Account").RequireAuthorization(Policies.Authenticated);

        me.MapPatch("/profile", async (UpdateProfileRequest body, ICommandHandler<UpdateProfile, CurrentUserResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateProfile(body.DisplayName), ct)).ToOk())
            .WithName("UpdateProfile")
            .WithSummary("Change the name shown on your account")
            .Produces<CurrentUserResponse>()
            .ProducesValidationProblem();

        me.MapPost("/email", async (ChangeEmailRequest body, ICommandHandler<RequestEmailChange, EmailChangeOutcome> handler, CancellationToken ct) =>
            {
                var result = await handler.Handle(new RequestEmailChange(body.NewEmail, body.CurrentPassword), ct);
                if (result.IsFailure)
                {
                    return result.ToProblem();
                }

                return result.Value.Refusal is { } refusal
                    ? Result.Failure(refusal).ToProblem()
                    : Results.Accepted(value: new EmailChangeRequested(result.Value.SentTo!));
            })
            .RequireRateLimiting(RateLimits.Auth)
            .WithName("RequestEmailChange")
            .WithSummary("Email a confirmation link to a new address; the account moves once it is used")
            .Produces<EmailChangeRequested>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        me.MapGet("/sessions", async (IQueryHandler<ListMySessions, IReadOnlyList<MySession>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMySessions(), ct)).ToOk())
            .WithName("ListMySessions")
            .WithSummary("Devices where you are signed in, this one first")
            .Produces<IReadOnlyList<MySession>>();

        me.MapDelete("/sessions/{id:guid}", async (Guid id, ICommandHandler<EndMySession, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new EndMySession(id), ct)).ToNoContent())
            .RequireRateLimiting(RateLimits.Session)
            .WithName("EndMySession")
            .WithSummary("Sign out one of your other devices")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        me.MapPost("/sessions/end-others", async (ICommandHandler<EndMyOtherSessions, EndedSessionsResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new EndMyOtherSessions(), ct)).ToOk())
            .RequireRateLimiting(RateLimits.Session)
            .WithName("EndMyOtherSessions")
            .WithSummary("Sign out every device except this one")
            .Produces<EndedSessionsResponse>();

        // Links from emails: they may be opened on any device, signed in or not. The token is the credential.
        var email = api.MapGroup("/auth/email").WithTags("Authentication").AllowAnonymous().RequireRateLimiting(RateLimits.Auth);

        email.MapPost("/confirm", async (EmailLinkRequest body, ICommandHandler<ConfirmEmailChange, EmailChangeConfirmed> handler, CancellationToken ct) =>
                (await handler.Handle(new ConfirmEmailChange(body.Token), ct)).ToOk())
            .WithName("ConfirmEmailChange")
            .WithSummary("Move the account to its new address, with the link emailed there")
            .Produces<EmailChangeConfirmed>()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        email.MapPost("/undo", async (EmailLinkRequest body, ICommandHandler<UndoEmailChange, EmailChangeConfirmed> handler, CancellationToken ct) =>
                (await handler.Handle(new UndoEmailChange(body.Token), ct)).ToOk())
            .WithName("UndoEmailChange")
            .WithSummary("Move the account back to its previous address; signs out everywhere and emails a reset link")
            .Produces<EmailChangeConfirmed>()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }
}
