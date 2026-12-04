using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Assessments;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Domain.Assessments;

namespace Phronesis.Api.Endpoints.Assessments;

public sealed record CreateAssessmentRequest(AssessmentKind Kind, string Title, string? Description);

/// <param name="TimeLimitMinutes">Required for timed tests and mock exams.</param>
/// <param name="MaxAttempts">Leave out for unlimited attempts.</param>
/// <param name="AnswerRelease">When learners see the answers (D-034). AfterClose needs a closing time.</param>
public sealed record AssessmentSettingsRequest(
    int? TimeLimitMinutes, int? MaxAttempts, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, AnswerRelease AnswerRelease,
    bool ShuffleQuestions, bool ShuffleOptions, string? Instructions);

public sealed record AssessmentQuestionsRequest(IReadOnlyList<Guid> Questions);

/// <summary>
/// Online assessments (P6.4): questions from the bank and how they are taken. Each is published as a learning
/// resource, which carries its title, classification, access, review and publishing (use the resource's endpoints
/// for those). Content staff work under <c>/admin/assessments</c>; active teachers under <c>/me/assessments</c>.
/// </summary>
internal sealed class AssessmentEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var mine = api.MapGroup("/me/assessments")
            .WithTags("Teacher Arena: my assessments")
            .RequireFeature(Features.Contributions)
            .RequirePermission(Permissions.Content.Contribute);
        MapShared(mine, "My");

        var admin = api.MapGroup("/admin/assessments")
            .WithTags("Staff Console: assessments")
            .RequirePermission(Permissions.Content.Manage);
        MapShared(admin, string.Empty);

        // The frozen assessment a resource version was sent for review with, answer keys included.
        foreach (var (route, permission, tag, prefix) in new[]
        {
            ("/me/resources/{id:guid}/assessment", Permissions.Content.Contribute, "Teacher Arena: my resources", "My"),
            ("/admin/resources/{id:guid}/assessment", Permissions.Content.Manage, "Staff Console: resources", string.Empty),
            ("/admin/content-review/{id:guid}/assessment", Permissions.Content.Review, "Staff Console: content review", "ForReview"),
        })
        {
            var endpoint = api.MapGet(route, async (Guid id, int? version, IQueryHandler<GetResourceAssessment, AssessmentVersionView> handler, CancellationToken ct) =>
                    (await handler.Handle(new GetResourceAssessment(id, version), ct)).ToOk())
                .RequirePermission(permission)
                .WithTags(tag)
                .WithName($"Get{prefix}ResourceAssessment")
                .WithSummary("The online assessment a version of this resource was sent for review with: every question as learners take it, with its answer key")
                .Produces<AssessmentVersionView>()
                .ProducesProblem(StatusCodes.Status404NotFound);
            if (prefix == "My")
            {
                endpoint.RequireFeature(Features.Contributions);
            }
        }
    }

    private static void MapShared(RouteGroupBuilder group, string prefix)
    {
        group.MapPost("/", async (CreateAssessmentRequest body, ICommandHandler<CreateAssessment, AssessmentDetail> handler, HttpContext http, CancellationToken ct) =>
                (await handler.Handle(new CreateAssessment(body.Kind, body.Title, body.Description), ct)).ToCreated(a => $"{http.Request.Path.Value!.TrimEnd('/')}/{a.Id}"))
            .WithName($"Create{prefix}Assessment")
            .WithSummary("Start a topical exercise, timed test or mock exam, and the resource it will be published as")
            .Produces<AssessmentDetail>(StatusCodes.Status201Created)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetAssessment, AssessmentDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new GetAssessment(id), ct)).ToOk())
            .WithName($"Get{prefix}Assessment")
            .WithSummary("An assessment: its questions, settings and the versions frozen for review")
            .Produces<AssessmentDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPut("/{id:guid}/settings", async (Guid id, AssessmentSettingsRequest body, ICommandHandler<ConfigureAssessment, AssessmentDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new ConfigureAssessment(
                    id, body.TimeLimitMinutes, body.MaxAttempts, body.OpensAt, body.ClosesAt, body.AnswerRelease, body.ShuffleQuestions, body.ShuffleOptions, body.Instructions), ct)).ToOk())
            .WithName($"Configure{prefix}Assessment")
            .WithSummary("Set the time limit, attempts, availability window, when answers are shown, shuffling and instructions")
            .Produces<AssessmentDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapPut("/{id:guid}/questions", async (Guid id, AssessmentQuestionsRequest body, ICommandHandler<SetAssessmentQuestions, AssessmentDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new SetAssessmentQuestions(id, body.Questions ?? []), ct)).ToOk())
            .WithName($"Set{prefix}AssessmentQuestions")
            .WithSummary("Choose the questions from the bank, in order")
            .Produces<AssessmentDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
