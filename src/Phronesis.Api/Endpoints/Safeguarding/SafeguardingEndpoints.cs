using Phronesis.Api.Authorization;
using Phronesis.Api.Errors;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Content;
using Phronesis.Application.Safeguarding;
using Phronesis.Application.Support;
using Phronesis.Domain.Common;
using Phronesis.Domain.Safeguarding;

namespace Phronesis.Api.Endpoints.Safeguarding;

/// <param name="SubjectId">The account, resource, question or answer it is about; leave out for Other.</param>
/// <param name="InDanger">Someone may be in danger now.</param>
public sealed record RaiseConcernRequest(ConcernSubject Subject, Guid? SubjectId, string Description, bool InDanger);

/// <param name="LearnerId">For a guardian, which linked learner.</param>
public sealed record BlockTeacherRequest(Guid TeacherUserId, Guid? LearnerId);

public sealed record AssignConcernRequest(Guid AssigneeUserId);

public sealed record ConcernSeverityRequest(ConcernSeverity Severity, string? Reason);

public sealed record ConcernTextRequest(string Text);

public sealed record ConcernReasonRequest(string Reason);

public sealed record CloseConcernRequest(ConcernOutcome Outcome, string Finding);

public sealed record RestrictUserRequest(RestrictionKind Kind, string Reason, DateTimeOffset? EndsAt, Guid? ConcernId);

public sealed record TakeDownRequest(string Reason, Guid? ConcernId);

/// <summary>
/// Safeguarding (P10.5): anyone signed in raises a concern and follows it, learners and guardians block teachers; staff work
/// through concerns, restrict people and take content down. Concerns about a member of staff are hidden from them.
/// </summary>
internal sealed class SafeguardingEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        MapMembers(api);
        MapConcerns(api);
        MapRestrictions(api);
        MapTakedowns(api);
    }

    private static void MapMembers(IEndpointRouteBuilder api)
    {
        var mine = api.MapGroup("/me").WithTags("Safeguarding").RequireAuthorization(Policies.Authenticated);

        mine.MapPost("/concerns", async (RaiseConcernRequest body, ICommandHandler<RaiseConcern, MyConcernView> handler, CancellationToken ct) =>
                (await handler.Handle(new RaiseConcern(body.Subject, body.SubjectId, body.Description, body.InDanger), ct)).ToOk())
            .WithName("RaiseConcern")
            .WithSummary("Tell safeguarding staff about a person, a resource, a class question or answer, or anything else that worries you")
            .Produces<MyConcernView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        mine.MapGet("/concerns", async (int? page, int? size, IQueryHandler<ListMyConcerns, PagedResult<MyConcernView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyConcerns(page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListMyConcerns")
            .WithSummary("Concerns you raised, newest first, and whether each is closed. What staff found isn't shown")
            .Produces<PageEnvelope<MyConcernView>>();

        mine.MapGet("/restrictions", async (IQueryHandler<ListMyRestrictions, IReadOnlyList<MyRestrictionView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListMyRestrictions(), ct)).ToOk())
            .WithName("ListMyRestrictions")
            .WithSummary("What you can't do for now, why, and until when")
            .Produces<IReadOnlyList<MyRestrictionView>>();

        mine.MapGet("/blocked-teachers", async (IQueryHandler<ListBlockedTeachers, IReadOnlyList<BlockedTeacherView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListBlockedTeachers(), ct)).ToOk())
            .WithName("ListBlockedTeachers")
            .WithSummary("Teachers blocked for you, and for learners linked to you")
            .Produces<IReadOnlyList<BlockedTeacherView>>();

        mine.MapPost("/blocked-teachers", async (BlockTeacherRequest body, ICommandHandler<BlockTeacher, BlockedTeacherView> handler, CancellationToken ct) =>
                (await handler.Handle(new BlockTeacher(body.TeacherUserId, body.LearnerId), ct)).ToOk())
            .WithName("BlockTeacher")
            .WithSummary("Stop new classes between a teacher and you, or a learner linked to you. The teacher isn't told; confirmed classes stay")
            .Produces<BlockedTeacherView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        mine.MapDelete("/blocked-teachers/{id:guid}", async (Guid id, ICommandHandler<UnblockTeacher, Unit> handler, CancellationToken ct) =>
                (await handler.Handle(new UnblockTeacher(id), ct)).ToNoContent())
            .WithName("UnblockTeacher")
            .WithSummary("Allow classes with the teacher again. A learner under 18 can't undo a guardian's block")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static void MapConcerns(IEndpointRouteBuilder api)
    {
        var desk = api.MapGroup("/admin/concerns").WithTags("Staff Console: safeguarding").RequirePermission(Permissions.Safeguarding.Concerns);

        desk.MapGet("/", async (
                ConcernStatus? status, ConcernSeverity? severity, ConcernSubject? subject, string? assignee, bool? escalated, bool? overdue, Guid? about, string? search,
                int? page, int? size, ICurrentUser user, IQueryHandler<ListConcerns, PagedResult<ConcernSummary>> handler, CancellationToken ct) =>
            {
                Guid? assigneeId = assignee switch
                {
                    "me" => user.RequiredUserId,
                    _ when Guid.TryParse(assignee, out var id) => id,
                    _ => null,
                };
                var filter = new ConcernFilter(status, severity, subject, assigneeId, assignee == "none", escalated ?? false, overdue ?? false, about, search);
                return (await handler.Handle(new ListConcerns(filter, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage();
            })
            .WithName("ListConcerns")
            .WithSummary("Safeguarding concerns: open ones first, urgent and escalated on top. assignee=me|none|<id>; about=<account>. Never any about you")
            .Produces<PageEnvelope<ConcernSummary>>();

        desk.MapGet("/handlers", async (IQueryHandler<ListConcernHandlers, IReadOnlyList<SupportAgentView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListConcernHandlers(), ct)).ToOk())
            .WithName("ListConcernHandlers")
            .WithSummary("Staff who can be given concerns")
            .Produces<IReadOnlyList<SupportAgentView>>();

        desk.MapGet("/{id:guid}", async (Guid id, IQueryHandler<GetConcern, ConcernView> handler, CancellationToken ct) =>
                (await handler.Handle(new GetConcern(id), ct)).ToOk())
            .WithName("GetConcern")
            .WithSummary("A concern with its record, restrictions on the person, and other concerns about them")
            .Produces<ConcernView>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        Change(desk.MapPost("/{id:guid}/assign", async (Guid id, AssignConcernRequest body, ICommandHandler<AssignConcern, ConcernView> handler, CancellationToken ct) =>
            (await handler.Handle(new AssignConcern(id, body.AssigneeUserId), ct)).ToOk()), "AssignConcern", "Take the concern on, or give it to someone, who is told");

        Change(desk.MapPut("/{id:guid}/severity", async (Guid id, ConcernSeverityRequest body, ICommandHandler<SetConcernSeverity, ConcernView> handler, CancellationToken ct) =>
            (await handler.Handle(new SetConcernSeverity(id, body.Severity, body.Reason), ct)).ToOk()), "SetConcernSeverity", "Change how serious it is. Urgent tells the admins at once");

        Change(desk.MapPost("/{id:guid}/notes", async (Guid id, ConcernTextRequest body, ICommandHandler<AddConcernNote, ConcernView> handler, CancellationToken ct) =>
            (await handler.Handle(new AddConcernNote(id, body.Text), ct)).ToOk()), "AddConcernNote", "Add a note to the concern's record. Only safeguarding staff see it");

        Change(desk.MapPost("/{id:guid}/escalate", async (Guid id, ConcernReasonRequest body, ICommandHandler<EscalateConcern, ConcernView> handler, CancellationToken ct) =>
            (await handler.Handle(new EscalateConcern(id, body.Reason), ct)).ToOk()), "EscalateConcern", "Bring it to the admins at once, saying why");

        Change(desk.MapPost("/{id:guid}/close", async (Guid id, CloseConcernRequest body, ICommandHandler<CloseConcern, ConcernView> handler, CancellationToken ct) =>
            (await handler.Handle(new CloseConcern(id, body.Outcome, body.Finding), ct)).ToOk()), "CloseConcern",
            "Close it with what was found and done. Whoever raised it is told it is closed, not what was found");

        Change(desk.MapPost("/{id:guid}/reopen", async (Guid id, ConcernReasonRequest body, ICommandHandler<ReopenConcern, ConcernView> handler, CancellationToken ct) =>
            (await handler.Handle(new ReopenConcern(id, body.Reason), ct)).ToOk()), "ReopenConcern", "Take a closed concern up again, saying why");

        static void Change(RouteHandlerBuilder route, string name, string summary) =>
            route.WithName(name).WithSummary(summary)
                .Produces<ConcernView>()
                .ProducesValidationProblem()
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static void MapRestrictions(IEndpointRouteBuilder api)
    {
        var desk = api.MapGroup("/admin").WithTags("Staff Console: safeguarding").RequirePermission(Permissions.Safeguarding.Restrict);

        desk.MapGet("/restrictions", async (
                Guid? user, bool? active, int? page, int? size, IQueryHandler<ListRestrictions, PagedResult<RestrictionView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListRestrictions(user, active ?? false, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListRestrictions")
            .WithSummary("Restrictions on people, newest first; narrow to one person, or to those in force")
            .Produces<PageEnvelope<RestrictionView>>();

        desk.MapPost("/users/{id:guid}/restrictions", async (Guid id, RestrictUserRequest body, ICommandHandler<RestrictUser, RestrictionView> handler, CancellationToken ct) =>
                (await handler.Handle(new RestrictUser(id, body.Kind, body.Reason, body.EndsAt, body.ConcernId), ct)).ToOk())
            .WithName("RestrictUser")
            .WithSummary("Stop someone from booking, teaching, asking in classes or publishing. They are told why")
            .Produces<RestrictionView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        desk.MapPost("/restrictions/{id:guid}/lift", async (Guid id, ICommandHandler<LiftRestriction, RestrictionView> handler, CancellationToken ct) =>
                (await handler.Handle(new LiftRestriction(id), ct)).ToOk())
            .WithName("LiftRestriction")
            .WithSummary("End a restriction now. The person is told")
            .Produces<RestrictionView>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static void MapTakedowns(IEndpointRouteBuilder api)
    {
        var desk = api.MapGroup("/admin/takedowns").WithTags("Staff Console: safeguarding").RequirePermission(Permissions.Content.Takedown);

        desk.MapGet("/", async (bool? pending, int? page, int? size, IQueryHandler<ListTakedowns, PagedResult<TakedownView>> handler, CancellationToken ct) =>
                (await handler.Handle(new ListTakedowns(pending ?? false, page ?? 1, size ?? PageRequest.DefaultSize), ct)).ToPage())
            .WithName("ListTakedowns")
            .WithSummary("Resources staff took down, newest first; pending=true for those still to be decided")
            .Produces<PageEnvelope<TakedownView>>();

        desk.MapPost("/{resourceId:guid}", async (Guid resourceId, TakeDownRequest body, ICommandHandler<TakeDownResource, TakedownView> handler, CancellationToken ct) =>
                (await handler.Handle(new TakeDownResource(resourceId, body.Reason, body.ConcernId), ct)).ToOk())
            .WithName("TakeDownResource")
            .WithSummary("Hide a published resource from everyone at once, buyers included. The authors are told why")
            .Produces<TakedownView>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        foreach (var (path, name, decision, summary) in new[]
                 {
                     ("restore", "RestoreResource", TakedownDecision.Restore, "Put the resource back as it was. The authors are told"),
                     ("withdraw", "WithdrawResourceForGood", TakedownDecision.Withdraw, "Keep the resource hidden for good. The authors are told"),
                 })
        {
            desk.MapPost($"/{{resourceId:guid}}/{path}", async (Guid resourceId, ICommandHandler<DecideTakedown, Unit> handler, CancellationToken ct) =>
                    (await handler.Handle(new DecideTakedown(resourceId, decision), ct)).ToNoContent())
                .WithName(name)
                .WithSummary(summary)
                .Produces(StatusCodes.Status204NoContent)
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status409Conflict);
        }
    }
}
