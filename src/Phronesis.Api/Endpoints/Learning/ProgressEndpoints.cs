using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Application.Learning;

namespace Phronesis.Api.Endpoints.Learning;

public sealed record AssignTeacherRequest(Guid TeacherUserId, Guid LearnerId, string SubjectCode);

/// <summary>
/// Progress analytics (P6.6), one report for each kind of viewer: the learner, a linked guardian (D-020), an
/// assigned teacher (their subjects only, D-033) and staff. Staff also assign teachers to learners.
/// </summary>
internal sealed class ProgressEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/me/learning/progress", async (IQueryHandler<GetMyProgress, LearnerProgressReport> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMyProgress(), ct)).ToOk())
            .RequireFeature(Features.Learning)
            .RequirePermission(Permissions.Learning.Workspace)
            .WithTags("Learner: workspace")
            .WithName("GetMyProgress")
            .WithSummary("Your progress: mastery by subject and sub-strand, assessment results and your timeline")
            .Produces<LearnerProgressReport>()
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapGet("/guardian/learners/{learnerId:guid}/progress", async (Guid learnerId, IQueryHandler<GetLearnerProgress, LearnerProgressReport> handler, CancellationToken ct) =>
                (await handler.Handle(new GetLearnerProgress(learnerId), ct)).ToOk())
            .RequireFeature(Features.Learning)
            .RequirePermission(Permissions.Guardian.Progress)
            .WithTags("Family portal")
            .WithName("GetLinkedLearnerProgress")
            .WithSummary("The progress of a learner you are linked to, when the link allows it")
            .Produces<LearnerProgressReport>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var teaching = api.MapGroup("/teacher/learners")
            .WithTags("Teacher Arena: my learners")
            .RequireFeature(Features.Learning)
            .RequirePermission(Permissions.Teaching.Learners);

        teaching.MapGet("/", async (IQueryHandler<ListMyLearners, IReadOnlyList<AssignmentView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyLearners(), ct)).ToOk())
            .WithName("ListMyLearners")
            .WithSummary("The learners you are assigned to, with the subjects")
            .Produces<IReadOnlyList<AssignmentView>>();

        teaching.MapGet("/{learnerId:guid}/progress", async (Guid learnerId, IQueryHandler<GetLearnerProgress, LearnerProgressReport> handler, CancellationToken ct) =>
                (await handler.Handle(new GetLearnerProgress(learnerId), ct)).ToOk())
            .WithName("GetAssignedLearnerProgress")
            .WithSummary("An assigned learner's progress in the subjects you are assigned for")
            .Produces<LearnerProgressReport>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var learners = api.MapGroup("/admin/learners")
            .WithTags("Staff Console: learners")
            .RequirePermission(Permissions.Learners.ViewProgress);

        learners.MapGet("/", async (string? search, int? grade, int? page, int? size, IQueryHandler<ListLearners, PagedResult<LearnerListItem>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListLearners(search, grade, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListLearners")
            .WithSummary("Learners, by name, email or admission number, with how many teachers each has")
            .Produces<PageEnvelope<LearnerListItem>>();

        learners.MapGet("/{learnerId:guid}", async (Guid learnerId, IQueryHandler<GetLearner, LearnerListItem> handler, CancellationToken ct) =>
                (await handler.Handle(new GetLearner(learnerId), ct)).ToOk())
            .WithName("GetLearner")
            .WithSummary("One learner: grade, subjects and status")
            .Produces<LearnerListItem>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        api.MapGet("/admin/learners/{learnerId:guid}/progress", async (Guid learnerId, IQueryHandler<GetLearnerProgress, LearnerProgressReport> handler, CancellationToken ct) =>
                (await handler.Handle(new GetLearnerProgress(learnerId), ct)).ToOk())
            .RequirePermission(Permissions.Learners.ViewProgress)
            .WithTags("Staff Console: learners")
            .WithName("GetLearnerProgress")
            .WithSummary("A learner's progress, in full")
            .Produces<LearnerProgressReport>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var assignments = api.MapGroup("/admin/teacher-assignments")
            .WithTags("Staff Console: learners")
            .RequirePermission(Permissions.Learners.AssignTeachers);

        assignments.MapGet("/", async (Guid? learner, Guid? teacher, IQueryHandler<ListTeacherAssignments, IReadOnlyList<AssignmentView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListTeacherAssignments(learner, teacher), ct)).ToOk())
            .WithName("ListTeacherAssignments")
            .WithSummary("Active teacher assignments, for a learner or a teacher")
            .Produces<IReadOnlyList<AssignmentView>>();

        assignments.MapGet("/qualified-teachers", async (Guid learner, string subject, IQueryHandler<ListQualifiedTeachers, IReadOnlyList<QualifiedTeacher>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListQualifiedTeachers(learner, subject), ct)).ToOk())
            .WithName("ListQualifiedTeachers")
            .WithSummary("Active teachers who teach the subject in the learner's grade, with how many learners each has")
            .Produces<IReadOnlyList<QualifiedTeacher>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        assignments.MapPost("/", async (AssignTeacherRequest body, ICommandHandler<AssignTeacher, AssignmentView> handler, CancellationToken ct) =>
                (await handler.Handle(new AssignTeacher(body.TeacherUserId, body.LearnerId, body.SubjectCode), ct)).ToOk())
            .WithName("AssignTeacher")
            .WithSummary("Assign an active teacher who teaches the subject in the learner's grade (D-033)")
            .Produces<AssignmentView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        assignments.MapDelete("/{id:guid}", async (Guid id, ICommandHandler<EndTeacherAssignment, bool> handler, CancellationToken ct) =>
                (await handler.Handle(new EndTeacherAssignment(id), ct)).ToOk())
            .WithName("EndTeacherAssignment")
            .WithSummary("End an assignment. The teacher stops seeing the learner's progress; the record is kept")
            .Produces<bool>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
