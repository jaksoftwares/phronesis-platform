using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Classes;
using Phronesis.Application.Features;
using Phronesis.Domain.Classes;

namespace Phronesis.Api.Endpoints.Classes;

/// <param name="StartsAt">When a group session starts, on a quarter hour, inside the teacher's available time.</param>
public sealed record ScheduleClassSessionRequest(DateTimeOffset StartsAt);

/// <param name="StartsAt">One-to-one classes: a start time from <c>GET /classes/{id}/times</c>.</param>
/// <param name="SessionId">Group classes: a session from <c>GET /classes/{id}/sessions</c>.</param>
/// <param name="ForLearnerId">Guardians: the linked learner the class is for. Leave out to book for yourself.</param>
/// <param name="Note">Optional: what the learner would like to cover, up to 500 characters.</param>
public sealed record BookClassRequest(DateTimeOffset? StartsAt, Guid? SessionId, Guid? ForLearnerId, string? Note);

/// <param name="Reason">Why, for the learner, up to 500 characters.</param>
public sealed record DeclineClassBookingRequest(string Reason);

/// <param name="Reason">Why. Required for teachers and staff (the learner is told); optional for learners. Up to 500 characters.</param>
public sealed record CancelClassBookingRequest(string? Reason);

/// <param name="StartsAt">One-to-one classes: the new start, inside the teacher's available time.</param>
/// <param name="SessionId">Group classes: another session of the same class.</param>
public sealed record RescheduleClassBookingRequest(DateTimeOffset? StartsAt, Guid? SessionId);

/// <param name="Reason">Why, for the learners, up to 500 characters.</param>
public sealed record CancelClassSessionRequest(string Reason);

/// <summary>
/// Booking (P8.3, O-05): staff schedule group sessions; learners and guardians request one-to-one times or take a
/// place in a group session; teachers confirm requests (using a session credit) or decline them. Requests lapse after
/// 48 hours or at the start time. Seats are taken under a row lock and capped by the database.
/// </summary>
internal sealed class BookingEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var admin = api.MapGroup("/admin/classes/{id:guid}/sessions")
            .WithTags("Staff Console: classes")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Classes.Manage);

        admin.MapGet("/", async (Guid id, IQueryHandler<ListClassSessions, IReadOnlyList<ClassSessionView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListClassSessions(id, ForStaff: true), ct)).ToOk())
            .WithName("ListClassOfferingSessions")
            .WithSummary("A class's sessions from now, with seats left, cancelled ones included")
            .Produces<IReadOnlyList<ClassSessionView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPost("/", async (Guid id, ScheduleClassSessionRequest body, ICommandHandler<ScheduleClassSession, ClassSessionView> handler, CancellationToken ct) =>
                (await handler.Handle(new ScheduleClassSession(id, body.StartsAt), ct)).ToOk())
            .WithName("ScheduleClassSession")
            .WithSummary("Schedule a session of a published group class, inside the teacher's available time and clear of their other classes")
            .Produces<ClassSessionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapGet("/{sessionId:guid}/bookings", async (Guid id, Guid sessionId, IQueryHandler<ListSessionBookings, IReadOnlyList<ClassBookingView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListSessionBookings(id, sessionId), ct)).ToOk())
            .WithName("ListSessionBookings")
            .WithSummary("Everyone booked into a session, with how each booking ended")
            .Produces<IReadOnlyList<ClassBookingView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        admin.MapPost("/{sessionId:guid}/move", async (Guid id, Guid sessionId, ScheduleClassSessionRequest body, ICommandHandler<MoveClassSession, ClassSessionView> handler, CancellationToken ct) =>
                (await handler.Handle(new MoveClassSession(id, sessionId, body.StartsAt), ct)).ToOk())
            .WithName("MoveClassSession")
            .WithSummary("Move a group session to another time in the teacher's available time; its places move with it")
            .Produces<ClassSessionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        admin.MapPost("/{sessionId:guid}/cancel", async (Guid id, Guid sessionId, CancelClassSessionRequest body, ICommandHandler<CancelClassSession, ClassSessionView> handler, CancellationToken ct) =>
                (await handler.Handle(new CancelClassSession(id, sessionId, body.Reason), ct)).ToOk())
            .WithName("CancelClassSession")
            .WithSummary("Cancel a session, saying why: every place ends and any credits come back")
            .Produces<ClassSessionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapPost("/admin/class-bookings/{id:guid}/cancel", async (Guid id, CancelClassBookingRequest body, ICommandHandler<CancelClassBooking, ClassBookingView> handler, CancellationToken ct) =>
                (await handler.Handle(new CancelClassBooking(id, BookingParty.Staff, body.Reason), ct)).ToOk())
            .WithTags("Staff Console: classes")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Classes.Manage)
            .WithName("CancelClassBookingAsStaff")
            .WithSummary("Cancel a booking, saying why; any credit comes back")
            .Produces<ClassBookingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapPost("/admin/class-bookings/{id:guid}/reschedule", async (Guid id, RescheduleClassBookingRequest body, ICommandHandler<RescheduleClassBooking, ClassBookingView> handler, CancellationToken ct) =>
                (await handler.Handle(new RescheduleClassBooking(id, BookingParty.Staff, body.StartsAt, body.SessionId), ct)).ToOk())
            .WithTags("Staff Console: classes")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Classes.Manage)
            .WithName("RescheduleClassBookingAsStaff")
            .WithSummary("Move a confirmed booking to another time or session, keeping its credit")
            .Produces<ClassBookingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var classes = api.MapGroup("/classes/{id:guid}")
            .WithTags("Classes")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Classes);

        classes.MapGet("/sessions", async (Guid id, IQueryHandler<ListClassSessions, IReadOnlyList<ClassSessionView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListClassSessions(id, ForStaff: false), ct)).ToOk())
            .WithName("ListClassSessions")
            .WithSummary("Upcoming sessions of a group class, with seats left")
            .Produces<IReadOnlyList<ClassSessionView>>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        classes.MapPost("/bookings", async (Guid id, BookClassRequest body, ICommandHandler<BookClass, ClassBookingView> handler, CancellationToken ct) =>
                (await handler.Handle(new BookClass(id, body.StartsAt, body.SessionId, body.ForLearnerId, body.Note), ct)).ToOk())
            .WithName("BookClass")
            .WithSummary("Request a one-to-one time (the teacher confirms, using a session credit) or take a place in a group session (confirmed at once)")
            .Produces<ClassBookingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapGet("/me/class-bookings", async (IQueryHandler<ListMyClassBookings, IReadOnlyList<ClassBookingView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyClassBookings(), ct)).ToOk())
            .WithTags("Classes")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Classes)
            .WithName("ListMyClassBookings")
            .WithSummary("Your class bookings, and those you made for learners linked to you, newest first")
            .Produces<IReadOnlyList<ClassBookingView>>();

        var mine = api.MapGroup("/me/class-bookings/{id:guid}")
            .WithTags("Classes")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Classes);

        mine.MapPost("/cancel", async (Guid id, CancelClassBookingRequest body, ICommandHandler<CancelClassBooking, ClassBookingView> handler, CancellationToken ct) =>
                (await handler.Handle(new CancelClassBooking(id, BookingParty.Learner, body.Reason), ct)).ToOk())
            .WithName("CancelMyClassBooking")
            .WithSummary("Withdraw a request, or cancel a class: 24 hours or more ahead the credit comes back; later it is used")
            .Produces<ClassBookingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapPost("/reschedule", async (Guid id, RescheduleClassBookingRequest body, ICommandHandler<RescheduleClassBooking, ClassBookingView> handler, CancellationToken ct) =>
                (await handler.Handle(new RescheduleClassBooking(id, BookingParty.Learner, body.StartsAt, body.SessionId), ct)).ToOk())
            .WithName("RescheduleMyClassBooking")
            .WithSummary("Move a confirmed class to another time or session, 24 hours or more ahead and twice at most, keeping the credit")
            .Produces<ClassBookingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        var teaching = api.MapGroup("/teacher/bookings")
            .WithTags("Teacher Arena: bookings")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Teaching.Classes);

        teaching.MapGet("/", async (BookingStatus? status, IQueryHandler<ListTeacherBookings, IReadOnlyList<ClassBookingView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListTeacherBookings(status), ct)).ToOk())
            .WithName("ListTeacherBookings")
            .WithSummary("Your 200 latest bookings by class time, latest first, optionally by status")
            .Produces<IReadOnlyList<ClassBookingView>>();

        teaching.MapPost("/{id:guid}/confirm", async (Guid id, ICommandHandler<ConfirmClassBooking, ClassBookingView> handler, CancellationToken ct) =>
                (await handler.Handle(new ConfirmClassBooking(id), ct)).ToOk())
            .WithName("ConfirmClassBooking")
            .WithSummary("Confirm a one-to-one request; one of the learner's session credits is used")
            .Produces<ClassBookingView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        teaching.MapPost("/{id:guid}/decline", async (Guid id, DeclineClassBookingRequest body, ICommandHandler<DeclineClassBooking, ClassBookingView> handler, CancellationToken ct) =>
                (await handler.Handle(new DeclineClassBooking(id, body.Reason), ct)).ToOk())
            .WithName("DeclineClassBooking")
            .WithSummary("Turn a request down, saying why; the time is freed")
            .Produces<ClassBookingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        teaching.MapPost("/{id:guid}/cancel", async (Guid id, CancelClassBookingRequest body, ICommandHandler<CancelClassBooking, ClassBookingView> handler, CancellationToken ct) =>
                (await handler.Handle(new CancelClassBooking(id, BookingParty.Teacher, body.Reason), ct)).ToOk())
            .WithName("CancelTeacherBooking")
            .WithSummary("Cancel a booking for one of your classes, saying why; the learner's credit comes back")
            .Produces<ClassBookingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        teaching.MapPost("/{id:guid}/reschedule", async (Guid id, RescheduleClassBookingRequest body, ICommandHandler<RescheduleClassBooking, ClassBookingView> handler, CancellationToken ct) =>
                (await handler.Handle(new RescheduleClassBooking(id, BookingParty.Teacher, body.StartsAt, body.SessionId), ct)).ToOk())
            .WithName("RescheduleTeacherBooking")
            .WithSummary("Move a confirmed one-to-one class to another of your open times, keeping the learner's credit")
            .Produces<ClassBookingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
