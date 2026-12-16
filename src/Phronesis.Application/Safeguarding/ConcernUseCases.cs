using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Classes;
using Phronesis.Application.Support;
using Phronesis.Domain.Classes;
using Phronesis.Domain.Common;
using Phronesis.Domain.Safeguarding;

namespace Phronesis.Application.Safeguarding;

// ---------------------------------------------------------------- views

/// <summary>A concern as whoever raised it sees it: what they wrote, and whether it is closed. Never what staff found or did.</summary>
public sealed record MyConcernView(
    Guid Id, string Reference, ConcernSubject Subject, string Description, DateTimeOffset RaisedAt, bool Closed, DateTimeOffset? ClosedAt);

/// <param name="About">The name of the person it is about, or what it is about.</param>
/// <param name="Overdue">Nobody has taken it on, and somebody should have by now.</param>
public sealed record ConcernSummary(
    Guid Id, string Reference, ConcernSubject Subject, string? About, ConcernSeverity Severity, ConcernStatus Status, Guid? AssigneeUserId, string? AssigneeName,
    bool Escalated, DateTimeOffset PickUpDue, bool Overdue, DateTimeOffset RaisedAt, ConcernOutcome? Outcome);

/// <param name="By">Null when the platform did it.</param>
public sealed record ConcernRecordView(Guid Id, ConcernRecordKind Kind, string Text, string? By, DateTimeOffset At);

/// <param name="SubjectId">The account, resource, question, answer or class incident it is about.</param>
/// <param name="Person">The person it is about, when there is one.</param>
/// <param name="Excerpt">The title or words it is about, as they were when it was raised.</param>
/// <param name="Restrictions">What the person can't do for now.</param>
/// <param name="Others">Other concerns about the same person, newest first.</param>
public sealed record ConcernView(
    Guid Id, string Reference, ConcernSubject Subject, Guid? SubjectId, SupportPerson? Person, string? Excerpt, SupportPerson RaisedBy, string Description,
    DateTimeOffset RaisedAt, ConcernSeverity Severity, ConcernStatus Status, Guid? AssigneeUserId, string? AssigneeName, DateTimeOffset PickUpDue, bool Overdue,
    DateTimeOffset? PickedUpAt, DateTimeOffset? EscalatedAt, ConcernOutcome? Outcome, DateTimeOffset? ClosedAt, IReadOnlyList<ConcernRecordView> Records,
    IReadOnlyList<RestrictionView> Restrictions, IReadOnlyList<ConcernSummary> Others);

// ---------------------------------------------------------------- anyone signed in

/// <summary>Raises a concern about a person, a resource, a class question or answer, or anything else.</summary>
/// <param name="SubjectId">What it is about; leave out for <see cref="ConcernSubject.Other"/>.</param>
/// <param name="InDanger">Someone may be in danger now.</param>
[Audited("safeguarding.concern_raise")]
public sealed record RaiseConcern(ConcernSubject Subject, Guid? SubjectId, string Description, bool InDanger) : ICommand<MyConcernView>;

internal sealed class RaiseConcernValidator : AbstractValidator<RaiseConcern>
{
    public RaiseConcernValidator()
    {
        RuleFor(c => c.Subject).IsInEnum().WithMessage("Choose what this is about.");
        RuleFor(c => c.Subject).NotEqual(ConcernSubject.Class).WithMessage("Raise a concern about a class from the class itself.");
        RuleFor(c => c.SubjectId).NotNull().When(c => c.Subject is not (ConcernSubject.Other or ConcernSubject.Class)).WithMessage("Say who or what this is about.");
    }
}

internal sealed class RaiseConcernHandler(
    ISafeguardingRepository repository, IConcernTargets targets, IClassMembership membership, ICurrentUser user, IAuditTrail audit, IClock clock)
    : ICommandHandler<RaiseConcern, MyConcernView>
{
    public async Task<Result<MyConcernView>> Handle(RaiseConcern command, CancellationToken cancellationToken)
    {
        var me = user.RequiredUserId;
        ConcernTarget? target = null;
        if (command.Subject != ConcernSubject.Other)
        {
            target = await targets.FindAsync(command.Subject, command.SubjectId!.Value, cancellationToken);

            // Questions and answers are seen only by the class.
            if (target is null || (target.ClassId is { } classId && await membership.RoleAsync(classId, me, cancellationToken) is null))
            {
                return SafeguardingErrors.SubjectNotFound;
            }

            if (command.Subject == ConcernSubject.Person && target.OwnerUserId == me)
            {
                return SafeguardingErrors.AboutYourself;
            }
        }

        var raised = Concern.Raise(
            await repository.NextNumberAsync(cancellationToken), command.Subject, command.Subject == ConcernSubject.Other ? null : command.SubjectId,
            target?.OwnerUserId, target?.Excerpt, me, command.Description, command.InDanger, clock.UtcNow);
        if (raised.IsFailure)
        {
            return raised.Error!;
        }

        repository.Add(raised.Value);
        audit.Record("safeguarding.concern_raise", nameof(Concern), raised.Value.Id.ToString(), after: new { raised.Value.Reference, raised.Value.Subject, raised.Value.Severity });
        return ConcernDesk.Mine(raised.Value);
    }
}

public sealed record ListMyConcerns(int Page, int Size) : IQuery<PagedResult<MyConcernView>>;

internal sealed class ListMyConcernsHandler(ISafeguardingRepository repository, ICurrentUser user) : IQueryHandler<ListMyConcerns, PagedResult<MyConcernView>>
{
    public async Task<Result<PagedResult<MyConcernView>>> Handle(ListMyConcerns query, CancellationToken cancellationToken)
    {
        var page = await repository.RaisedByAsync(user.RequiredUserId, new PageRequest(query.Page, query.Size), cancellationToken);
        return new PagedResult<MyConcernView>(page.Items.Select(ConcernDesk.Mine).ToList(), page.Page, page.Size, page.TotalItems);
    }
}

// ---------------------------------------------------------------- safeguarding staff

public static class SafeguardingErrors
{
    public static readonly Error SubjectNotFound = Error.NotFound("safeguarding.subject_not_found", "We couldn't find what this is about.");

    public static readonly Error AboutYourself = Error.Conflict("safeguarding.about_yourself", "You can't report yourself. Choose \"something else\" to tell us what worries you.");

    public static readonly Error NotHandler = new ValidationError(new Dictionary<string, string[]>
    {
        ["assigneeUserId"] = ["Choose someone who handles safeguarding concerns."],
    });
}

/// <summary>Steps every staff action on a concern shares: find it unless it is about the caller, and show it.</summary>
internal sealed class ConcernDesk(ISafeguardingRepository repository, ISupportDirectory directory, ICurrentUser user, IClock clock)
{
    public Guid Me => user.RequiredUserId;

    public static MyConcernView Mine(Concern c) =>
        new(c.Id, c.Reference, c.Subject, c.Description, c.RaisedAt, c.Status == ConcernStatus.Closed, c.ClosedAt);

    /// <summary>The concern, or null if there is none or it is about the caller.</summary>
    public async Task<Concern?> FindAsync(Guid id, CancellationToken ct) =>
        await repository.FindConcernAsync(id, ct) is { } concern && concern.SubjectUserId != Me ? concern : null;

    public async Task<PagedResult<ConcernSummary>> ListAsync(ConcernFilter filter, PageRequest page, CancellationToken ct)
    {
        var found = await repository.ConcernsAsync(filter, Me, clock.UtcNow, page, ct);
        var ids = found.Items.SelectMany(c => new[] { c.SubjectUserId, c.AssigneeUserId }).OfType<Guid>().Distinct().ToList();
        var people = await directory.PeopleAsync(ids, ct);
        return new PagedResult<ConcernSummary>(found.Items.Select(c => Summary(c, people)).ToList(), found.Page, found.Size, found.TotalItems);
    }

    public async Task<ConcernView> ViewAsync(Concern c, CancellationToken ct)
    {
        var restrictions = c.SubjectUserId is { } about ? await repository.ActiveRestrictionsAsync(about, clock.UtcNow, ct) : [];
        var others = c.SubjectUserId is { } person
            ? (await ListAsync(new ConcernFilter(null, null, null, null, false, false, false, person, null), new PageRequest(1, 20), ct)).Items.Where(o => o.Id != c.Id).ToList()
            : [];
        var ids = c.Records.Select(r => r.ByUserId).Append(c.SubjectUserId).Append(c.AssigneeUserId).Append(c.RaisedByUserId).OfType<Guid>()
            .Concat(restrictions.Select(r => r.ImposedByUserId)).Distinct().ToList();
        var people = await directory.PeopleAsync(ids, ct);
        return new ConcernView(
            c.Id, c.Reference, c.Subject, c.SubjectId, c.SubjectUserId is { } s ? Person(people, s) : null, c.Excerpt, Person(people, c.RaisedByUserId), c.Description,
            c.RaisedAt, c.Severity, c.Status, c.AssigneeUserId, Name(people, c.AssigneeUserId), c.PickUpDue, c.IsOverdueAt(clock.UtcNow), c.PickedUpAt, c.EscalatedAt,
            c.Outcome, c.ClosedAt,
            c.Records.OrderBy(r => r.At).ThenBy(r => r.Id).Select(r => new ConcernRecordView(r.Id, r.Kind, r.Text, Name(people, r.ByUserId), r.At)).ToList(),
            restrictions.Select(r => RestrictionView.Of(r, people, clock.UtcNow)).ToList(), others);
    }

    private ConcernSummary Summary(Concern c, IReadOnlyDictionary<Guid, SupportPerson> people) =>
        new(c.Id, c.Reference, c.Subject, Name(people, c.SubjectUserId) ?? c.Excerpt, c.Severity, c.Status, c.AssigneeUserId, Name(people, c.AssigneeUserId),
            c.EscalatedAt is not null, c.PickUpDue, c.IsOverdueAt(clock.UtcNow), c.RaisedAt, c.Outcome);

    private static SupportPerson Person(IReadOnlyDictionary<Guid, SupportPerson> people, Guid id) =>
        people.GetValueOrDefault(id) ?? new SupportPerson(id, "Former user", string.Empty);

    private static string? Name(IReadOnlyDictionary<Guid, SupportPerson> people, Guid? id) => id is { } known ? Person(people, known).Name : null;
}

public sealed record ListConcerns(ConcernFilter Filter, int Page, int Size) : IQuery<PagedResult<ConcernSummary>>;

internal sealed class ListConcernsHandler(ConcernDesk desk) : IQueryHandler<ListConcerns, PagedResult<ConcernSummary>>
{
    public async Task<Result<PagedResult<ConcernSummary>>> Handle(ListConcerns query, CancellationToken cancellationToken) =>
        await desk.ListAsync(query.Filter with { Search = string.IsNullOrWhiteSpace(query.Filter.Search) ? null : query.Filter.Search.Trim() },
            new PageRequest(query.Page, query.Size), cancellationToken);
}

public sealed record GetConcern(Guid Id) : IQuery<ConcernView>;

internal sealed class GetConcernHandler(ConcernDesk desk) : IQueryHandler<GetConcern, ConcernView>
{
    public async Task<Result<ConcernView>> Handle(GetConcern query, CancellationToken cancellationToken) =>
        await desk.FindAsync(query.Id, cancellationToken) is { } concern ? await desk.ViewAsync(concern, cancellationToken) : ConcernErrors.NotFound;
}

/// <summary>Staff who can be given concerns.</summary>
public sealed record ListConcernHandlers : IQuery<IReadOnlyList<SupportAgentView>>;

internal sealed class ListConcernHandlersHandler(ISupportDirectory directory) : IQueryHandler<ListConcernHandlers, IReadOnlyList<SupportAgentView>>
{
    public async Task<Result<IReadOnlyList<SupportAgentView>>> Handle(ListConcernHandlers query, CancellationToken cancellationToken) =>
        Result.Success<IReadOnlyList<SupportAgentView>>(
            (await directory.HoldersAsync(SafeguardingTeam.RoleKeys, cancellationToken)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .Select(p => new SupportAgentView(p.Id, p.Name)).ToList());
}

/// <summary>Gives a concern to someone who handles them, or takes it on.</summary>
[Audited("safeguarding.concern_assign")]
public sealed record AssignConcern(Guid Id, Guid AssigneeUserId) : ICommand<ConcernView>;

internal sealed class AssignConcernHandler(ConcernDesk desk, ISupportDirectory directory, IAuditTrail audit, IClock clock) : ICommandHandler<AssignConcern, ConcernView>
{
    public async Task<Result<ConcernView>> Handle(AssignConcern command, CancellationToken cancellationToken)
    {
        if (await desk.FindAsync(command.Id, cancellationToken) is not { } concern)
        {
            return ConcernErrors.NotFound;
        }

        if ((await directory.HoldersAsync(SafeguardingTeam.RoleKeys, cancellationToken)).FirstOrDefault(p => p.Id == command.AssigneeUserId) is not { } assignee)
        {
            return SafeguardingErrors.NotHandler;
        }

        var before = new { concern.AssigneeUserId, concern.Status };
        var assigned = concern.Assign(assignee.Id, assignee.Name, desk.Me, clock.UtcNow);
        if (assigned.IsFailure)
        {
            return assigned.Error!;
        }

        audit.Record("safeguarding.concern_assign", nameof(Concern), concern.Id.ToString(), before, new { concern.AssigneeUserId, concern.Status });
        return await desk.ViewAsync(concern, cancellationToken);
    }
}

[Audited("safeguarding.concern_severity")]
public sealed record SetConcernSeverity(Guid Id, ConcernSeverity Severity, string? Reason) : ICommand<ConcernView>;

internal sealed class SetConcernSeverityValidator : AbstractValidator<SetConcernSeverity>
{
    public SetConcernSeverityValidator()
    {
        RuleFor(c => c.Severity).IsInEnum().WithMessage("Choose how serious it is.");
        RuleFor(c => c.Reason).MaximumLength(ConcernTexts.MaxReason).WithMessage(ConcernTexts.ReasonTooLong);
    }
}

internal sealed class SetConcernSeverityHandler(ConcernDesk desk, IAuditTrail audit, IClock clock) : ICommandHandler<SetConcernSeverity, ConcernView>
{
    public async Task<Result<ConcernView>> Handle(SetConcernSeverity command, CancellationToken cancellationToken)
    {
        if (await desk.FindAsync(command.Id, cancellationToken) is not { } concern)
        {
            return ConcernErrors.NotFound;
        }

        var before = new { concern.Severity };
        var judged = concern.Judge(command.Severity, command.Reason, desk.Me, clock.UtcNow);
        if (judged.IsFailure)
        {
            return judged.Error!;
        }

        audit.Record("safeguarding.concern_severity", nameof(Concern), concern.Id.ToString(), before, new { concern.Severity });
        return await desk.ViewAsync(concern, cancellationToken);
    }
}

internal static class ConcernTexts
{
    public const int MaxReason = 500;
    public const string ReasonTooLong = "Use up to 500 characters.";

    /// <summary>Class incidents keep a note of at most this length.</summary>
    public const int MaxFinding = ClassIncident.MaxNoteLength;
}

/// <summary>Adds a note to the record. Only safeguarding staff see it.</summary>
[Audited("safeguarding.concern_note")]
public sealed record AddConcernNote(Guid Id, string Text) : ICommand<ConcernView>;

internal sealed class AddConcernNoteValidator : AbstractValidator<AddConcernNote>
{
    public AddConcernNoteValidator() =>
        RuleFor(c => c.Text).Must(t => t?.Trim().Length is > 0 and <= ConcernRecord.MaxTextLength)
            .WithMessage($"Write the note, in up to {ConcernRecord.MaxTextLength} characters.");
}

internal sealed class AddConcernNoteHandler(ConcernDesk desk, IAuditTrail audit, IClock clock) : ICommandHandler<AddConcernNote, ConcernView>
{
    public async Task<Result<ConcernView>> Handle(AddConcernNote command, CancellationToken cancellationToken)
    {
        if (await desk.FindAsync(command.Id, cancellationToken) is not { } concern)
        {
            return ConcernErrors.NotFound;
        }

        concern.AddNote(command.Text, desk.Me, clock.UtcNow);

        // The words stay in the concern's own record: more staff read the audit trail than handle concerns.
        audit.Record("safeguarding.concern_note", nameof(Concern), concern.Id.ToString(), after: new { concern.Reference });
        return await desk.ViewAsync(concern, cancellationToken);
    }
}

/// <summary>Brings a concern to the Admins and Super Admins at once.</summary>
[Audited("safeguarding.concern_escalate")]
public sealed record EscalateConcern(Guid Id, string Reason) : ICommand<ConcernView>;

internal sealed class EscalateConcernValidator : AbstractValidator<EscalateConcern>
{
    public EscalateConcernValidator() =>
        RuleFor(c => c.Reason).Must(t => t?.Trim().Length is > 0 and <= ConcernTexts.MaxReason).WithMessage("Say why, in up to 500 characters.");
}

internal sealed class EscalateConcernHandler(ConcernDesk desk, IAuditTrail audit, IClock clock) : ICommandHandler<EscalateConcern, ConcernView>
{
    public async Task<Result<ConcernView>> Handle(EscalateConcern command, CancellationToken cancellationToken)
    {
        if (await desk.FindAsync(command.Id, cancellationToken) is not { } concern)
        {
            return ConcernErrors.NotFound;
        }

        var escalated = concern.Escalate(command.Reason, desk.Me, clock.UtcNow);
        if (escalated.IsFailure)
        {
            return escalated.Error!;
        }

        audit.Record("safeguarding.concern_escalate", nameof(Concern), concern.Id.ToString(), after: new { concern.Reference });
        return await desk.ViewAsync(concern, cancellationToken);
    }
}

/// <summary>Closes a concern with what was found and done. One raised from a class is settled there too.</summary>
[Audited("safeguarding.concern_close")]
public sealed record CloseConcern(Guid Id, ConcernOutcome Outcome, string Finding) : ICommand<ConcernView>;

internal sealed class CloseConcernValidator : AbstractValidator<CloseConcern>
{
    public CloseConcernValidator()
    {
        RuleFor(c => c.Outcome).IsInEnum().WithMessage("Choose how it ended.");
        RuleFor(c => c.Finding).Must(t => t?.Trim().Length is > 0 and <= ConcernTexts.MaxFinding)
            .WithMessage($"Record what you found and did, in up to {ConcernTexts.MaxFinding} characters.");
    }
}

internal sealed class CloseConcernHandler(ConcernDesk desk, IClassIncidentRepository incidents, IAuditTrail audit, IClock clock) : ICommandHandler<CloseConcern, ConcernView>
{
    public async Task<Result<ConcernView>> Handle(CloseConcern command, CancellationToken cancellationToken)
    {
        if (await desk.FindAsync(command.Id, cancellationToken) is not { } concern)
        {
            return ConcernErrors.NotFound;
        }

        var now = clock.UtcNow;
        var closed = concern.Close(command.Outcome, command.Finding, desk.Me, now);
        if (closed.IsFailure)
        {
            return closed.Error!;
        }

        if (concern is { Subject: ConcernSubject.Class, SubjectId: { } incidentId } && await incidents.FindAsync(incidentId, cancellationToken) is { IsOpen: true } incident)
        {
            // Whoever raised it reads this note, so it never carries the finding.
            incident.Resolve(command.Outcome != ConcernOutcome.NoActionNeeded, desk.Me, ForReporter(command.Outcome), now);
        }

        audit.Record("safeguarding.concern_close", nameof(Concern), concern.Id.ToString(), after: new { concern.Reference, concern.Outcome });
        return await desk.ViewAsync(concern, cancellationToken);
    }

    private static string ForReporter(ConcernOutcome outcome) => outcome switch
    {
        ConcernOutcome.NoActionNeeded => "We looked into what you told us, and nothing more needs to be done. Tell us again if anything else worries you.",
        _ => "We looked into what you told us, and acted on it. To protect everyone involved, we can't share the details.",
    };
}

[Audited("safeguarding.concern_reopen")]
public sealed record ReopenConcern(Guid Id, string Reason) : ICommand<ConcernView>;

internal sealed class ReopenConcernValidator : AbstractValidator<ReopenConcern>
{
    public ReopenConcernValidator() =>
        RuleFor(c => c.Reason).Must(t => t?.Trim().Length is > 0 and <= ConcernTexts.MaxReason).WithMessage("Say why, in up to 500 characters.");
}

internal sealed class ReopenConcernHandler(ConcernDesk desk, IAuditTrail audit, IClock clock) : ICommandHandler<ReopenConcern, ConcernView>
{
    public async Task<Result<ConcernView>> Handle(ReopenConcern command, CancellationToken cancellationToken)
    {
        if (await desk.FindAsync(command.Id, cancellationToken) is not { } concern)
        {
            return ConcernErrors.NotFound;
        }

        var before = new { concern.Outcome };
        var reopened = concern.Reopen(command.Reason, desk.Me, clock.UtcNow);
        if (reopened.IsFailure)
        {
            return reopened.Error!;
        }

        audit.Record("safeguarding.concern_reopen", nameof(Concern), concern.Id.ToString(), before, new { concern.Status });
        return await desk.ViewAsync(concern, cancellationToken);
    }
}

// ---------------------------------------------------------------- the system

/// <summary>Run every few minutes: escalates concerns nobody took on in time. Returns how many.</summary>
public sealed record RunConcernTimers : ICommand<int>;

internal sealed class RunConcernTimersHandler(ISafeguardingRepository repository, IClock clock) : ICommandHandler<RunConcernTimers, int>
{
    public async Task<Result<int>> Handle(RunConcernTimers command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        return (await repository.NotTakenOnAsync(now, cancellationToken)).Count(c => c.Escalate("Nobody took this on in time.", by: null, now).IsSuccess);
    }
}
