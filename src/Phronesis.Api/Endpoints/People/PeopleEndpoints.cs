using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.People;

namespace Phronesis.Api.Endpoints.People;

/// <summary>Learner and guardian details (onboarding and account), and the reference lists the forms use.</summary>
internal sealed class PeopleEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/reference", async (IQueryHandler<GetReferenceData, ReferenceDataResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new GetReferenceData(), ct)).ToOk())
            .AllowAnonymous()
            .WithTags("Reference")
            .WithName("GetReferenceData")
            .WithSummary("Counties, grades and each grade's subjects")
            .Produces<ReferenceDataResponse>();

        var learner = api.MapGroup("/me/learner-profile").WithTags("Account").RequirePermission(Permissions.Learner.Profile);

        learner.MapGet("/", async (IQueryHandler<GetMyLearnerProfile, LearnerProfileResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyLearnerProfile(), ct)).ToOk())
            .WithName("GetMyLearnerProfile")
            .WithSummary("Your learner details, with your admission number")
            .Produces<LearnerProfileResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        learner.MapPut("/", async (SaveMyLearnerProfile body, ICommandHandler<SaveMyLearnerProfile, LearnerProfileResponse> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToOk())
            .WithName("SaveMyLearnerProfile")
            .WithSummary("Give or update your learner details; the first save issues your admission number")
            .Produces<LearnerProfileResponse>()
            .ProducesValidationProblem();

        var guardian = api.MapGroup("/me/guardian-profile").WithTags("Account").RequirePermission(Permissions.Guardian.Profile);

        guardian.MapGet("/", async (IQueryHandler<GetMyGuardianProfile, GuardianProfileResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyGuardianProfile(), ct)).ToOk())
            .WithName("GetMyGuardianProfile")
            .WithSummary("Your parent or guardian details")
            .Produces<GuardianProfileResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        guardian.MapPut("/", async (SaveMyGuardianProfile body, ICommandHandler<SaveMyGuardianProfile, GuardianProfileResponse> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToOk())
            .WithName("SaveMyGuardianProfile")
            .WithSummary("Give or update your county and phone number")
            .Produces<GuardianProfileResponse>()
            .ProducesValidationProblem();
    }
}
