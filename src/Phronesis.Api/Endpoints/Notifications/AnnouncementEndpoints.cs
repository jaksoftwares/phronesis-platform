using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Features;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Notifications;

namespace Phronesis.Api.Endpoints.Notifications;

/// <param name="Groups">Who it is for: learners, guardians, teachers or staff.</param>
/// <param name="Grades">Narrows learners, guardians and teachers to these grades.</param>
/// <param name="ClassId">Narrows learners, guardians and teachers to one class.</param>
/// <param name="ShowUntil">When it stops being listed; empty to keep it listed.</param>
public sealed record SaveAnnouncementRequest(
    string Title, string Body, IReadOnlyList<AnnouncementGroup>? Groups, IReadOnlyList<int>? Grades, Guid? ClassId, DateTimeOffset? ShowUntil);

/// <param name="PublishAt">When to publish it; empty publishes it now.</param>
public sealed record PublishAnnouncementRequest(DateTimeOffset? PublishAt);

public sealed record AnnouncementAudienceRequest(IReadOnlyList<AnnouncementGroup>? Groups, IReadOnlyList<int>? Grades, Guid? ClassId);

/// <summary>Announcements (P9.2): staff write and schedule them; everyone reads the ones sent to them.</summary>
internal sealed class AnnouncementEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var mine = api.MapGroup("/me/announcements")
            .WithTags("Announcements")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Messaging);

        mine.MapGet("/", async (int? page, int? size, IQueryHandler<ListMyAnnouncements, PagedResult<MyAnnouncementView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyAnnouncements(page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListMyAnnouncements")
            .WithSummary("Announcements sent to you that are still showing, newest first, with whether you have read them")
            .Produces<PageEnvelope<MyAnnouncementView>>();

        mine.MapPost("/{id:guid}/read", async (Guid id, ICommandHandler<ReadMyAnnouncement, MyAnnouncementView> handler, CancellationToken ct) =>
                (await handler.Handle(new ReadMyAnnouncement(id), ct)).ToOk())
            .WithName("ReadMyAnnouncement")
            .WithSummary("Open an announcement sent to you: marks it, and its notification, read")
            .Produces<MyAnnouncementView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var admin = api.MapGroup("/admin/announcements")
            .WithTags("Staff Console: announcements")
            .RequireFeature(Features.Messaging)
            .RequirePermission(Permissions.Announcements.Manage);

        admin.MapGet("/", async (AnnouncementStatus? status, int? page, int? size, IQueryHandler<ListAnnouncements, PagedResult<AnnouncementView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListAnnouncements(status, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListAnnouncements")
            .WithSummary("Every announcement, most recently changed first, optionally by status, with how many it reached and read it")
            .Produces<PageEnvelope<AnnouncementView>>();

        admin.MapPost("/", async (SaveAnnouncementRequest body, ICommandHandler<CreateAnnouncement, AnnouncementView> handler, CancellationToken ct) =>
                (await handler.Handle(new CreateAnnouncement(body.Title, body.Body, body.Groups, body.Grades, body.ClassId, body.ShowUntil), ct)).ToOk())
            .WithName("CreateAnnouncement")
            .WithSummary("Write an announcement as a draft")
            .Produces<AnnouncementView>()
            .ProducesValidationProblem();

        admin.MapPost("/audience", async (AnnouncementAudienceRequest body, IQueryHandler<CountAnnouncementAudience, AudienceSize> handler, CancellationToken ct) =>
                (await handler.Handle(new CountAnnouncementAudience(body.Groups, body.Grades, body.ClassId), ct)).ToOk())
            .WithName("CountAnnouncementAudience")
            .WithSummary("How many active accounts an audience reaches now")
            .Produces<AudienceSize>()
            .ProducesValidationProblem();

        admin.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetAnnouncement, AnnouncementView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetAnnouncement(id), ct)).ToOk())
            .WithName("GetAnnouncement")
            .WithSummary("An announcement with its audience, schedule and how many have read it")
            .Produces<AnnouncementView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPut("/{id:guid}", async (Guid id, SaveAnnouncementRequest body, ICommandHandler<UpdateAnnouncement, AnnouncementView> handler, CancellationToken ct) =>
                (await handler.Handle(new UpdateAnnouncement(id, body.Title, body.Body, body.Groups, body.Grades, body.ClassId, body.ShowUntil), ct)).ToOk())
            .WithName("UpdateAnnouncement")
            .WithSummary("Change a draft or scheduled announcement")
            .Produces<AnnouncementView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/{id:guid}/publish", async (Guid id, PublishAnnouncementRequest body, ICommandHandler<PublishAnnouncement, AnnouncementView> handler, CancellationToken ct) =>
                (await handler.Handle(new PublishAnnouncement(id, body.PublishAt), ct)).ToOk())
            .WithName("PublishAnnouncement")
            .WithSummary("Publish an announcement now, or schedule it for a later time (up to 90 days ahead)")
            .Produces<AnnouncementView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/{id:guid}/withdraw", async (Guid id, ICommandHandler<WithdrawAnnouncement, AnnouncementView> handler, CancellationToken ct) =>
                (await handler.Handle(new WithdrawAnnouncement(id), ct)).ToOk())
            .WithName("WithdrawAnnouncement")
            .WithSummary("Take a scheduled announcement back to draft, or take a published one down for everyone")
            .Produces<AnnouncementView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
