using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Application.People;

namespace Phronesis.Api.Endpoints.People;

/// <summary>The applicant's own application to teach (Teacher Arena). Hidden until teacher applications are released.</summary>
internal sealed class TeacherEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var application = api.MapGroup("/me/teacher-application")
            .WithTags("Teacher Arena")
            .RequireFeature(Features.TeacherApplications)
            .RequirePermission(Permissions.Teacher.Application);

        application.MapGet("/", async (IQueryHandler<GetMyTeacherApplication, TeacherApplicationResponse> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyTeacherApplication(), ct)).ToOk())
            .WithName("GetMyTeacherApplication")
            .WithSummary("Your application to teach: where it is, what you've filled in and its history")
            .Produces<TeacherApplicationResponse>();

        application.MapPut("/details", async (SaveMyTeacherDetails body, ICommandHandler<SaveMyTeacherDetails, TeacherApplicationResponse> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToOk())
            .WithName("SaveMyTeacherDetails")
            .WithSummary("Step 1: your details, qualifications and experience. The first save starts your application")
            .Produces<TeacherApplicationResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        application.MapPut("/competences", async (SaveMyTeacherCompetences body, ICommandHandler<SaveMyTeacherCompetences, TeacherApplicationResponse> handler, CancellationToken ct) =>
                (await handler.Handle(body, ct)).ToOk())
            .WithName("SaveMyTeacherCompetences")
            .WithSummary("Step 2: the grades and subjects you can teach")
            .Produces<TeacherApplicationResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
