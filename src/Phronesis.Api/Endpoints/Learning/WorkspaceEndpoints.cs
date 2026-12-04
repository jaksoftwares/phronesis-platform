using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Application.Learning;

namespace Phronesis.Api.Endpoints.Learning;

/// <param name="Seconds">For time spent: 1 to 300 seconds since the last report.</param>
public sealed record ActivityRequest(ActivityKind Kind, int? Seconds);

/// <summary>
/// The learner's workspace (P6.1) and activity (P6.2): dashboard, history, bookmarks and progress by sub-strand.
/// The learning screens report opens, time and completion; only those totals are kept.
/// </summary>
internal sealed class WorkspaceEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var workspace = api.MapGroup("/me/learning")
            .WithTags("Learner: workspace")
            .RequireFeature(Features.Learning)
            .RequirePermission(Permissions.Learning.Workspace);

        workspace.MapGet("/", async (IQueryHandler<GetWorkspace, WorkspaceDashboard> handler, CancellationToken ct) =>
                (await handler.Handle(new GetWorkspace(), ct)).ToOk())
            .WithName("GetWorkspace")
            .WithSummary("Your dashboard: continue learning, recently viewed, recent attempts and your subjects")
            .Produces<WorkspaceDashboard>();

        workspace.MapGet("/history", async (int? page, int? size, IQueryHandler<GetLearningHistory, PagedResult<WorkspaceResource>> handler, CancellationToken ct) =>
                (await handler.Handle(new GetLearningHistory(page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("GetLearningHistory")
            .WithSummary("Everything you have opened, most recent first")
            .Produces<PageEnvelope<WorkspaceResource>>();

        workspace.MapGet("/bookmarks", async (int? page, int? size, IQueryHandler<GetBookmarks, PagedResult<WorkspaceResource>> handler, CancellationToken ct) =>
                (await handler.Handle(new GetBookmarks(page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("GetBookmarks")
            .WithSummary("Resources you saved, most recent first")
            .Produces<PageEnvelope<WorkspaceResource>>();

        workspace.MapPut("/bookmarks/{resourceId:guid}", async (Guid resourceId, ICommandHandler<SetBookmark, bool> handler, CancellationToken ct) =>
                (await handler.Handle(new SetBookmark(resourceId, true), ct)).ToOk())
            .WithName("SaveBookmark")
            .WithSummary("Save a resource to come back to")
            .Produces<bool>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        workspace.MapDelete("/bookmarks/{resourceId:guid}", async (Guid resourceId, ICommandHandler<SetBookmark, bool> handler, CancellationToken ct) =>
                (await handler.Handle(new SetBookmark(resourceId, false), ct)).ToOk())
            .WithName("RemoveBookmark")
            .WithSummary("Remove a saved resource")
            .Produces<bool>();

        workspace.MapPost("/resources/{resourceId:guid}/activity", async (Guid resourceId, ActivityRequest body, ICommandHandler<RecordActivity, WorkspaceResource> handler, CancellationToken ct) =>
                (await handler.Handle(new RecordActivity(resourceId, body.Kind, body.Seconds), ct)).ToOk())
            .WithName("RecordActivity")
            .WithSummary("Report that you opened a resource, spent time with it (up to 5 minutes per report) or finished it")
            .Produces<WorkspaceResource>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        workspace.MapGet("/subjects/{code}/progress", async (string code, IQueryHandler<GetMySubjectProgress, SubjectProgress> handler, CancellationToken ct) =>
                (await handler.Handle(new GetMySubjectProgress(code), ct)).ToOk())
            .WithName("GetMySubjectProgress")
            .WithSummary("Your progress in a subject in your grade, sub-strand by sub-strand: resources finished and best assessment score")
            .Produces<SubjectProgress>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
