using Phronesis.Api.Authorization;
using Phronesis.Api.Endpoints.Reporting;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Compliance;
using Phronesis.Domain.Common;
using Phronesis.Domain.Compliance;

namespace Phronesis.Api.Endpoints.Compliance;

/// <param name="LearnerId">The learner's profile id, when a guardian asks for a learner under 18. Leave it out for one's own account.</param>
internal sealed record AccountDeletionBody(Guid? LearnerId, string? Reason);

internal sealed record ApproveDeletionBody(string? GuardianAgreement);

internal sealed record RefuseDeletionBody(string Reason);

/// <summary>
/// People's rights over their data (P10.4): a copy of it, made without asking staff, and deletion, which a Super Admin or
/// Admin approves. Suspended people can't sign in and write to the help desk instead.
/// </summary>
internal sealed class DataRequestEndpoints : IEndpointModule
{
    private const string ZipType = "application/zip";

    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        MapMine(endpoints.MapGroup("/me/data-requests").RequireAuthorization(Policies.Authenticated).WithTags("Privacy"));
        MapStaff(endpoints.MapGroup("/admin/data-requests").RequirePermission(Permissions.Privacy.Requests).WithTags("Privacy"));
    }

    private static void MapMine(RouteGroupBuilder mine)
    {
        mine.MapGet("/", async (IQueryHandler<ListMyDataRequests, IReadOnlyList<MyDataRequest>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyDataRequests(), ct)).ToOk())
            .WithName("ListMyDataRequests")
            .WithSummary("Your requests for a copy of your data or to delete an account, newest first")
            .Produces<IReadOnlyList<MyDataRequest>>();

        mine.MapPost("/copy", async (ICommandHandler<RequestMyData, MyDataRequest> handler, CancellationToken ct) => Accepted(await handler.Handle(new RequestMyData(), ct)))
            .WithName("RequestMyData")
            .WithSummary("Ask for a copy of the data held about you. You are told when it is ready to download; it is kept for 7 days. One a day")
            .Produces<MyDataRequest>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapPost("/deletion", async (AccountDeletionBody body, ICommandHandler<RequestAccountDeletion, MyDataRequest> handler, CancellationToken ct) =>
                Accepted(await handler.Handle(new RequestAccountDeletion(body.LearnerId, body.Reason), ct)))
            .WithName("RequestAccountDeletion")
            .WithSummary("Ask for your account to be deleted, or that of a learner under 18 whose guardian you are. Staff decide; nothing is deleted before that")
            .Produces<MyDataRequest>(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapDelete("/{id:guid}", async (Guid id, ICommandHandler<WithdrawDeletionRequest, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new WithdrawDeletionRequest(id), ct)).ToNoContent())
            .WithName("WithdrawDeletionRequest")
            .WithSummary("Take back a deletion request, while it waits for staff")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapGet("/{id:guid}/file", async (Guid id, ICommandHandler<DownloadMyData, MyDataFile> handler, HttpContext http, CancellationToken ct) =>
            {
                var file = await handler.Handle(new DownloadMyData(id), ct);
                return file.IsFailure ? file.ToProblem() : ReportFiles.Private(http, Results.Stream(file.Value.Content, ZipType, file.Value.FileName));
            })
            .WithName("DownloadMyData")
            .WithSummary("Download the copy of your data. Recorded")
            .Produces(StatusCodes.Status200OK, contentType: ZipType)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static void MapStaff(RouteGroupBuilder staff)
    {
        staff.MapGet("/", async (
                DataRequestKind? kind, DataRequestStatus? status, IQueryHandler<ListDataRequests, PagedResult<DataRequestItem>> handler, CancellationToken ct,
                int page = 1, int size = PageRequest.DefaultSize) =>
                (await handler.Handle(new ListDataRequests(kind, status, page, size), ct)).ToPage())
            .WithName("ListDataRequests")
            .WithSummary("Data requests: deletions waiting for a decision first, the longest waiting at the top")
            .Produces<PageEnvelope<DataRequestItem>>();

        staff.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetDataRequest, DataRequestDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new GetDataRequest(id), ct)).ToOk())
            .WithName("GetDataRequest")
            .WithSummary("One request, with what must be settled before the account can be deleted")
            .Produces<DataRequestDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        staff.MapPost("/{id:guid}/approve", async (Guid id, ApproveDeletionBody body, ICommandHandler<ApproveDeletionRequest, DataRequestDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new ApproveDeletionRequest(id, body.GuardianAgreement), ct)).ToOk())
            .WithName("ApproveDeletionRequest")
            .WithSummary("Approve a deletion. It is carried out within a minute or so and can't be undone. Not your own")
            .Produces<DataRequestDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        staff.MapPost("/{id:guid}/refuse", async (Guid id, RefuseDeletionBody body, ICommandHandler<RefuseDeletionRequest, DataRequestDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new RefuseDeletionRequest(id, body.Reason), ct)).ToOk())
            .WithName("RefuseDeletionRequest")
            .WithSummary("Refuse a deletion, with a reason the person reads")
            .Produces<DataRequestDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static IResult Accepted(Result<MyDataRequest> requested) =>
        requested.IsFailure ? requested.ToProblem() : Results.Accepted("/api/v1/me/data-requests", requested.Value);
}
