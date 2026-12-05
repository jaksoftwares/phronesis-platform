using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Application.Learning;

namespace Phronesis.Api.Endpoints.Learning;

/// <param name="LearnerIds">Learner profile IDs, all assigned to you in the subject.</param>
public sealed record SetWorkRequest(Guid ResourceId, string SubjectCode, IReadOnlyList<Guid> LearnerIds, string? Note, DateTimeOffset? DueAt);

/// <summary>
/// Assigned work (P6.1): a teacher sets a published resource for learners assigned to them in a subject (D-033),
/// and follows who has done it; the learner sees it on their home.
/// </summary>
internal sealed class AssignedWorkEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var work = api.MapGroup("/teacher/work")
            .WithTags("Teacher Arena: assigned work")
            .RequireFeature(Features.Learning)
            .RequirePermission(Permissions.Teaching.Learners);

        work.MapGet("/", async (IQueryHandler<ListMyWork, IReadOnlyList<TeacherWorkItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyWork(), ct)).ToOk())
            .WithName("ListMyWork")
            .WithSummary("Work you've set and not withdrawn, newest first, with how each learner is getting on")
            .Produces<IReadOnlyList<TeacherWorkItem>>();

        work.MapGet("/resources", async (int grade, string subject, string? search, int? page, int? size, IQueryHandler<ListWorkResources, PagedResult<WorkResource>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListWorkResources(grade, subject, search, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListWorkResources")
            .WithSummary("Published resources for a grade and subject, to set as work")
            .Produces<PageEnvelope<WorkResource>>();

        work.MapPost("/", async (SetWorkRequest body, ICommandHandler<SetWork, TeacherWorkItem> handler, CancellationToken ct) =>
                (await handler.Handle(new SetWork(body.ResourceId, body.SubjectCode, body.LearnerIds, body.Note, body.DueAt), ct)).ToOk())
            .WithName("SetWork")
            .WithSummary("Set a published resource as work for learners assigned to you in the subject")
            .Produces<TeacherWorkItem>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        work.MapDelete("/{id:guid}", async (Guid id, ICommandHandler<WithdrawWork, bool> handler, CancellationToken ct) =>
                (await handler.Handle(new WithdrawWork(id), ct)).ToOk())
            .WithName("WithdrawWork")
            .WithSummary("Withdraw work you set. Learners stop seeing it; the record is kept")
            .Produces<bool>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapGet("/me/learning/assigned-work", async (IQueryHandler<GetMyAssignedWork, IReadOnlyList<LearnerWorkItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyAssignedWork(), ct)).ToOk())
            .RequireFeature(Features.Learning)
            .RequirePermission(Permissions.Learning.Workspace)
            .WithTags("Learner: workspace")
            .WithName("GetMyAssignedWork")
            .WithSummary("Work your teachers have set you: due soonest first, with how far you've got")
            .Produces<IReadOnlyList<LearnerWorkItem>>()
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
