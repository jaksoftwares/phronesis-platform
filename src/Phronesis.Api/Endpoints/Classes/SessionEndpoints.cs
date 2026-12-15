using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Classes;
using Phronesis.Application.Features;
using Phronesis.Domain.Classes;

namespace Phronesis.Api.Endpoints.Classes;

/// <param name="MeetLink">A Google Meet link, like <c>https://meet.google.com/abc-defg-hij</c>.</param>
public sealed record SetSessionMeetLinkRequest(string MeetLink);

/// <summary>
/// Sessions (P8.5): the teacher (or staff) adds the Google Meet link by hand; confirmed bookings then become
/// scheduled and only the people booked in see the link. Reminders go out 24 hours, 2 hours and 15 minutes before,
/// and the teacher's say when the link is still missing.
/// </summary>
internal sealed class SessionEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var teaching = api.MapGroup("/teacher/sessions")
            .WithTags("Teacher Arena: bookings")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Teaching.Classes);

        teaching.MapGet("/", async (IQueryHandler<ListTaughtSessions, IReadOnlyList<TaughtSessionView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListTaughtSessions(), ct)).ToOk())
            .WithName("ListTaughtSessions")
            .WithSummary("Your sessions from the last 7 days on, soonest first: group sessions and booked one-to-one classes, with their Meet links")
            .Produces<IReadOnlyList<TaughtSessionView>>();

        teaching.MapPut("/{id:guid}/meet-link", async (Guid id, SetSessionMeetLinkRequest body, ICommandHandler<SetSessionMeetLink, ClassSessionView> handler, CancellationToken ct) =>
                (await handler.Handle(new SetSessionMeetLink(id, BookingParty.Teacher, body.MeetLink), ct)).ToOk())
            .WithName("SetTaughtSessionMeetLink")
            .WithSummary("Add or change the Google Meet link for one of your sessions; the learners booked in are told it's ready")
            .Produces<ClassSessionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapPut("/admin/classes/{id:guid}/sessions/{sessionId:guid}/meet-link", async (
                Guid id, Guid sessionId, SetSessionMeetLinkRequest body, ICommandHandler<SetSessionMeetLink, ClassSessionView> handler, CancellationToken ct) =>
                (await handler.Handle(new SetSessionMeetLink(sessionId, BookingParty.Staff, body.MeetLink, id), ct)).ToOk())
            .WithTags("Staff Console: classes")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Classes.Manage)
            .WithName("SetClassSessionMeetLink")
            .WithSummary("Add or change a session's Google Meet link; the teacher and the learners booked in are told")
            .Produces<ClassSessionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
