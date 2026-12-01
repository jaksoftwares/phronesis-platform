using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.People;
using Phronesis.Domain.Common;
using Phronesis.Domain.People;

namespace Phronesis.Api.Endpoints.People;

public sealed record InviteLearnerRequest(string Email, Relationship Relationship, bool IsPrimaryPayer, bool Consent);

public sealed record UpdateLearnerLinkRequest(Relationship Relationship, bool IsPrimaryPayer);

public sealed record InviteGuardianRequest(string Email);

public sealed record VisibilityRequest(bool Progress, bool Attendance, bool Payments);

public sealed record LinkTokenRequest(string Token);

public sealed record AcceptLinkRequest(string Token, Relationship? Relationship, bool IsPrimaryPayer, bool Consent);

/// <summary>Learner–guardian links: the Family portal, the learner's guardians, and accepting invitations.</summary>
internal sealed class LinkEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var family = api.MapGroup("/me/linked-learners").WithTags("Family").RequirePermission(Permissions.Guardian.Links);

        family.MapGet("/", async (IQueryHandler<ListLinkedLearners, IReadOnlyList<LinkedLearnerItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListLinkedLearners(), ct)).ToOk())
            .WithName("ListLinkedLearners")
            .WithSummary("Your linked learners and invitations still open")
            .Produces<IReadOnlyList<LinkedLearnerItem>>();

        family.MapPost("/invitations", async (InviteLearnerRequest body, ICommandHandler<InviteLearner, Unit> handler, CancellationToken ct) =>
            {
                var result = await handler.Handle(new InviteLearner(body.Email, body.Relationship, body.IsPrimaryPayer, body.Consent), ct);
                return result.IsSuccess ? Results.Accepted() : result.ToProblem();
            })
            .WithName("InviteLearner")
            .WithSummary("Invite a learner by email, giving your consent; they accept to link")
            .Produces(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        family.MapPatch("/{id:guid}", async (Guid id, UpdateLearnerLinkRequest body, ICommandHandler<UpdateLearnerLink, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateLearnerLink(id, body.Relationship, body.IsPrimaryPayer), ct)).ToNoContent())
            .WithName("UpdateLearnerLink")
            .WithSummary("Change your relationship, or whether you're the learner's main payer")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);

        family.MapDelete("/{id:guid}", async (Guid id, ICommandHandler<EndLearnerLink, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new EndLearnerLink(id), ct)).ToNoContent())
            .WithName("EndLearnerLink")
            .WithSummary("End a link, or withdraw an invitation")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);

        var guardians = api.MapGroup("/me/guardians").WithTags("Account").RequirePermission(Permissions.Learner.Guardians);

        guardians.MapGet("/", async (IQueryHandler<ListMyGuardians, IReadOnlyList<LinkedGuardianItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyGuardians(), ct)).ToOk())
            .WithName("ListMyGuardians")
            .WithSummary("Your linked parents and guardians, and invitations still open")
            .Produces<IReadOnlyList<LinkedGuardianItem>>()
            .ProducesProblem(StatusCodes.Status409Conflict);

        guardians.MapPost("/invitations", async (InviteGuardianRequest body, ICommandHandler<InviteGuardian, Unit> handler, CancellationToken ct) =>
            {
                var result = await handler.Handle(new InviteGuardian(body.Email), ct);
                return result.IsSuccess ? Results.Accepted() : result.ToProblem();
            })
            .WithName("InviteGuardian")
            .WithSummary("Invite a parent or guardian by email; they accept and give consent")
            .Produces(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        guardians.MapPut("/{id:guid}/visibility", async (Guid id, VisibilityRequest body, ICommandHandler<ChangeGuardianVisibility, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new ChangeGuardianVisibility(id, body.Progress, body.Attendance, body.Payments), ct)).ToNoContent())
            .WithName("ChangeGuardianVisibility")
            .WithSummary("From 18, choose what a linked guardian can see")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        guardians.MapDelete("/{id:guid}", async (Guid id, ICommandHandler<EndGuardianLink, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new EndGuardianLink(id), ct)).ToNoContent())
            .WithName("EndGuardianLink")
            .WithSummary("Withdraw an invitation, or (from 18) end a link")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        var links = api.MapGroup("/links").WithTags("Family").RequireAuthorization(Policies.Authenticated);

        links.MapPost("/preview", async (LinkTokenRequest body, IQueryHandler<PreviewLink, LinkPreview> handler, CancellationToken ct) =>
                (await handler.Handle(new PreviewLink(body.Token), ct)).ToOk())
            .WithName("PreviewLink")
            .WithSummary("Who sent a link invitation, and whether it was sent to you")
            .Produces<LinkPreview>()
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        links.MapPost("/accept", async (AcceptLinkRequest body, ICommandHandler<AcceptLink, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new AcceptLink(body.Token, body.Relationship, body.IsPrimaryPayer, body.Consent), ct)).ToNoContent())
            .WithName("AcceptLink")
            .WithSummary("Accept a link invitation; a guardian gives consent and their relationship")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
    }
}
