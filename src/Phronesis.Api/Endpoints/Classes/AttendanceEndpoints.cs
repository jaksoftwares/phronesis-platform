using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Classes;
using Phronesis.Application.Features;
using Phronesis.Domain.Classes;

namespace Phronesis.Api.Endpoints.Classes;

/// <param name="Rating">1 to 5.</param>
/// <param name="Comment">Optional, up to 1,000 characters. Seen by the teacher and staff only.</param>
public sealed record GiveClassFeedbackRequest(int Rating, string? Comment);

/// <param name="Description">What happened, up to 2,000 characters.</param>
public sealed record ClassIncidentRequest(string Description);

/// <param name="Marks">One mark per learner: present, late, absent or excused.</param>
public sealed record MarkClassAttendanceRequest(IReadOnlyList<AttendanceMark> Marks);

/// <param name="Notes">What was covered and what to practise, up to 2,000 characters; shared with the learners. Empty clears them.</param>
public sealed record SetSessionNotesRequest(string? Notes);

/// <param name="Upheld">True if it happened. Upholding a missed class returns the learners' credits.</param>
/// <param name="Note">What you found, up to 2,000 characters; the person who raised it is told.</param>
public sealed record ResolveClassIncidentRequest(bool Upheld, string Note);

/// <summary>
/// After the class (P8.6): joining through the platform (each join recorded), attendance and notes by the teacher,
/// feedback by the learner's side, missed-class reports and concerns, and their review by safeguarding.
/// </summary>
internal sealed class AttendanceEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var mine = api.MapGroup("/me/class-bookings/{id:guid}")
            .WithTags("Classes")
            .RequireAuthorization(Policies.Authenticated)
            .RequireFeature(Features.Classes);

        mine.MapPost("/join", async (Guid id, ICommandHandler<JoinClass, ClassJoinView> handler, CancellationToken ct) =>
                (await handler.Handle(new JoinClass(id), ct)).ToOk())
            .WithName("JoinClass")
            .WithSummary("Join a scheduled class, from 15 minutes before it until it ends: the join is recorded and the Meet link returned")
            .Produces<ClassJoinView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapPost("/feedback", async (Guid id, GiveClassFeedbackRequest body, ICommandHandler<GiveClassFeedback, ClassBookingView> handler, CancellationToken ct) =>
                (await handler.Handle(new GiveClassFeedback(id, body.Rating, body.Comment), ct)).ToOk())
            .WithName("GiveClassFeedback")
            .WithSummary("Rate a class the learner attended, once, within 14 days; seen by the teacher and staff, never published")
            .Produces<ClassBookingView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapPost("/report-no-show", async (Guid id, ClassIncidentRequest body, ICommandHandler<ReportTeacherNoShow, ClassIncidentView> handler, CancellationToken ct) =>
                (await handler.Handle(new ReportTeacherNoShow(id, body.Description), ct)).ToOk())
            .WithName("ReportTeacherNoShow")
            .WithSummary("Report that the teacher didn't hold the class (15 minutes after the start until 48 hours after the end); staff review it")
            .Produces<ClassIncidentView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapPost("/concerns", async (Guid id, ClassIncidentRequest body, ICommandHandler<RaiseClassConcern, ClassIncidentView> handler, CancellationToken ct) =>
                (await handler.Handle(new RaiseClassConcern(id, BookingParty.Learner, body.Description), ct)).ToOk())
            .WithName("RaiseClassConcern")
            .WithSummary("Raise a concern about a class with the safeguarding team")
            .Produces<ClassIncidentView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var teaching = api.MapGroup("/teacher/sessions/{id:guid}")
            .WithTags("Teacher Arena: bookings")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Teaching.Classes);

        teaching.MapGet("/", async (Guid id, IQueryHandler<GetTaughtSession, TaughtSessionDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new GetTaughtSession(id), ct)).ToOk())
            .WithName("GetTaughtSession")
            .WithSummary("One of your sessions with everyone booked in and who joined")
            .Produces<TaughtSessionDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        teaching.MapPost("/join", async (Guid id, ICommandHandler<JoinTaughtSession, ClassJoinView> handler, CancellationToken ct) =>
                (await handler.Handle(new JoinTaughtSession(id), ct)).ToOk())
            .WithName("JoinTaughtSession")
            .WithSummary("Open your session, from 30 minutes before it until it ends: the join is recorded and the Meet link returned")
            .Produces<ClassJoinView>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        teaching.MapPost("/attendance", async (Guid id, MarkClassAttendanceRequest body, ICommandHandler<MarkClassAttendance, TaughtSessionDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new MarkClassAttendance(id, body.Marks), ct)).ToOk())
            .WithName("MarkClassAttendance")
            .WithSummary("Mark learners present, late, absent (credit used) or excused (credit returned), once, up to 7 days after the class")
            .Produces<TaughtSessionDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        teaching.MapPut("/notes", async (Guid id, SetSessionNotesRequest body, ICommandHandler<SetSessionNotes, TaughtSessionDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new SetSessionNotes(id, body.Notes), ct)).ToOk())
            .WithName("SetSessionNotes")
            .WithSummary("Write up the session for the learners booked in, once it has started")
            .Produces<TaughtSessionDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        teaching.MapPost("/concerns", async (Guid id, ClassIncidentRequest body, ICommandHandler<RaiseClassConcern, ClassIncidentView> handler, CancellationToken ct) =>
                (await handler.Handle(new RaiseClassConcern(id, BookingParty.Teacher, body.Description), ct)).ToOk())
            .WithName("RaiseTaughtSessionConcern")
            .WithSummary("Raise a concern about one of your sessions with the safeguarding team")
            .Produces<ClassIncidentView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound);

        var incidents = api.MapGroup("/admin/class-incidents")
            .WithTags("Staff Console: safeguarding")
            .RequireFeature(Features.Classes)
            .RequirePermission(Permissions.Safeguarding.Incidents);

        incidents.MapGet("/", async (ClassIncidentStatus? status, IQueryHandler<ListClassIncidents, IReadOnlyList<ClassIncidentView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListClassIncidents(status), ct)).ToOk())
            .WithName("ListClassIncidents")
            .WithSummary("Class incidents: open ones oldest first, others newest first")
            .Produces<IReadOnlyList<ClassIncidentView>>();

        incidents.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetClassIncident, ClassIncidentDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new GetClassIncident(id), ct)).ToOk())
            .WithName("GetClassIncident")
            .WithSummary("An incident with the session's bookings and who joined")
            .Produces<ClassIncidentDetail>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        incidents.MapPost("/{id:guid}/resolve", async (Guid id, ResolveClassIncidentRequest body, ICommandHandler<ResolveClassIncident, ClassIncidentDetail> handler, CancellationToken ct) =>
                (await handler.Handle(new ResolveClassIncident(id, body.Upheld, body.Note), ct)).ToOk())
            .WithName("ResolveClassIncident")
            .WithSummary("Uphold or dismiss an incident with a note; upholding a missed class returns the learners' credits")
            .Produces<ClassIncidentDetail>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }
}
