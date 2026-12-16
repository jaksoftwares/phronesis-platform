using System.Globalization;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Safeguarding;

/// <summary>What a concern is about.</summary>
public enum ConcernSubject
{
    Person = 1,

    /// <summary>A lesson, paper or other resource.</summary>
    Resource,

    /// <summary>A question asked in a class.</summary>
    ClassQuestion,

    /// <summary>An answer given in a class.</summary>
    ClassAnswer,

    /// <summary>Something that happened in a class, raised from the class itself (P8.6).</summary>
    Class,

    Other,
}

public enum ConcernSeverity
{
    Normal = 1,
    High,

    /// <summary>Someone may be in danger now.</summary>
    Urgent,
}

public enum ConcernStatus
{
    /// <summary>Nobody has taken it on yet.</summary>
    New = 1,

    InProgress,

    Closed,
}

public enum ConcernOutcome
{
    /// <summary>It was right to raise it, and something was done.</summary>
    ActionTaken = 1,

    NoActionNeeded,

    /// <summary>Handed to the police, children's services or another authority.</summary>
    Referred,
}

public enum ConcernRecordKind
{
    Note = 1,
    Assigned,
    Severity,
    Escalated,

    /// <summary>A restriction or takedown made because of it.</summary>
    Action,

    Closed,
    Reopened,
}

/// <summary>One line of a concern's record. Never changed or removed.</summary>
public sealed class ConcernRecord : Entity
{
    public const int MaxTextLength = 4000;

    private ConcernRecord()
    {
    }

    internal ConcernRecord(Guid concernId, ConcernRecordKind kind, string text, Guid? by, DateTimeOffset at) =>
        (ConcernId, Kind, Text, ByUserId, At) = (concernId, kind, text, by, at);

    public Guid ConcernId { get; private set; }

    public ConcernRecordKind Kind { get; private set; }

    public string Text { get; private set; } = string.Empty;

    /// <summary>Null when the platform did it.</summary>
    public Guid? ByUserId { get; private set; }

    public DateTimeOffset At { get; private set; }
}

/// <summary>
/// A safeguarding concern (P10.5): raised by anyone signed in, or from a class. Safeguarding staff judge how serious it
/// is, take it on, keep a dated record of what they do, and close it with an outcome. Whoever raised it sees only that it
/// was received and closed.
/// </summary>
public sealed class Concern : AggregateRoot
{
    public const int MaxDescriptionLength = 4000;
    public const int MaxExcerptLength = 500;

    private readonly List<ConcernRecord> _records = [];

    private Concern()
    {
    }

    public long Number { get; private set; }

    public string Reference => string.Create(CultureInfo.InvariantCulture, $"C-{Number:D5}");

    public ConcernSubject Subject { get; private set; }

    /// <summary>The account, resource, question, answer or class incident; none for <see cref="ConcernSubject.Other"/>.</summary>
    public Guid? SubjectId { get; private set; }

    /// <summary>The person it is about: the account itself, or who wrote or taught it. They can never handle it.</summary>
    public Guid? SubjectUserId { get; private set; }

    /// <summary>The title or words it is about, as they were when it was raised.</summary>
    public string? Excerpt { get; private set; }

    public Guid RaisedByUserId { get; private set; }

    public string Description { get; private set; } = string.Empty;

    public DateTimeOffset RaisedAt { get; private set; }

    public ConcernSeverity Severity { get; private set; }

    public ConcernStatus Status { get; private set; }

    public Guid? AssigneeUserId { get; private set; }

    /// <summary>When somebody should have taken it on by, in working time.</summary>
    public DateTimeOffset PickUpDue { get; private set; }

    public DateTimeOffset? PickedUpAt { get; private set; }

    public DateTimeOffset? EscalatedAt { get; private set; }

    public ConcernOutcome? Outcome { get; private set; }

    public Guid? ClosedByUserId { get; private set; }

    public DateTimeOffset? ClosedAt { get; private set; }

    public IReadOnlyList<ConcernRecord> Records => _records.AsReadOnly();

    public bool IsOverdueAt(DateTimeOffset at) => Status == ConcernStatus.New && PickUpDue <= at;

    /// <summary>How long safeguarding staff have to take it on, in working time.</summary>
    public static TimeSpan PickUpWithin(ConcernSeverity severity) => severity switch
    {
        ConcernSeverity.Urgent => TimeSpan.FromHours(1),
        ConcernSeverity.High => TimeSpan.FromHours(4),
        _ => WorkingHours.Day,
    };

    /// <param name="number">The next number, reserved by the caller.</param>
    /// <param name="inDanger">Whoever raises it thinks someone may be in danger now.</param>
    public static Result<Concern> Raise(
        long number, ConcernSubject subject, Guid? subjectId, Guid? subjectUserId, string? excerpt, Guid raisedBy, string? description, bool inDanger, DateTimeOffset at)
    {
        var text = description?.Trim() ?? string.Empty;
        if (text.Length is 0 or > MaxDescriptionLength)
        {
            return Result.Failure<Concern>(new ValidationError(new Dictionary<string, string[]>
            {
                ["description"] = [$"Say what worries you, in up to {MaxDescriptionLength} characters."],
            }));
        }

        // Anything about how someone behaves is looked at sooner than, say, a mistake in a paper.
        var severity = inDanger ? ConcernSeverity.Urgent
            : subject is ConcernSubject.Resource or ConcernSubject.Other ? ConcernSeverity.Normal
            : ConcernSeverity.High;
        var concern = Make(number, subject, subjectId, subjectUserId, excerpt, raisedBy, text, severity, at);
        concern.Raise(new ConcernRaised(concern.Id, severity, at));
        return concern;
    }

    /// <summary>The same for a concern raised from a class. Safeguarding staff have been told by the class already.</summary>
    public static Concern FromClass(long number, Guid incidentId, Guid? aboutUserId, string? classTitle, Guid raisedBy, string description, DateTimeOffset at) =>
        Make(number, ConcernSubject.Class, incidentId, aboutUserId, classTitle, raisedBy, description, ConcernSeverity.High, at);

    private static Concern Make(
        long number, ConcernSubject subject, Guid? subjectId, Guid? subjectUserId, string? excerpt, Guid raisedBy, string description, ConcernSeverity severity, DateTimeOffset at) => new()
        {
            Number = number,
            Subject = subject,
            SubjectId = subjectId,
            SubjectUserId = subjectUserId,
            Excerpt = excerpt is { Length: > MaxExcerptLength } ? excerpt[..(MaxExcerptLength - 1)] + "…" : excerpt,
            RaisedByUserId = raisedBy,
            Description = description,
            RaisedAt = at,
            Severity = severity,
            Status = ConcernStatus.New,
            PickUpDue = WorkingHours.Add(at, PickUpWithin(severity)),
        };

    /// <summary>Gives it to someone (or takes it on oneself).</summary>
    public Result Assign(Guid to, string toName, Guid by, DateTimeOffset at)
    {
        if (Status == ConcernStatus.Closed)
        {
            return Result.Failure(ConcernErrors.Closed);
        }

        if (to == SubjectUserId)
        {
            return Result.Failure(ConcernErrors.AboutThem);
        }

        if (to == AssigneeUserId)
        {
            return Result.Success();
        }

        AssigneeUserId = to;
        Status = ConcernStatus.InProgress;
        PickedUpAt ??= at;
        Record(ConcernRecordKind.Assigned, to == by ? $"{toName} took this on." : $"Given to {toName}.", by, at);
        if (to != by)
        {
            Raise(new ConcernAssigned(Id, to, at));
        }

        return Result.Success();
    }

    /// <summary>Changes how serious it is. While nobody has taken it on, the time to do so is counted again from when it was raised.</summary>
    public Result Judge(ConcernSeverity severity, string? why, Guid by, DateTimeOffset at)
    {
        if (Status == ConcernStatus.Closed)
        {
            return Result.Failure(ConcernErrors.Closed);
        }

        if (severity == Severity)
        {
            return Result.Success();
        }

        Record(ConcernRecordKind.Severity, $"Changed from {Severity} to {severity}.{(string.IsNullOrWhiteSpace(why) ? string.Empty : " " + why.Trim())}", by, at);
        Severity = severity;
        PickUpDue = WorkingHours.Add(RaisedAt, PickUpWithin(severity));
        if (severity == ConcernSeverity.Urgent && EscalatedAt is null)
        {
            EscalatedAt = at;
            Raise(new ConcernEscalated(Id, at));
        }

        return Result.Success();
    }

    public Result AddNote(string text, Guid by, DateTimeOffset at)
    {
        // Also after it is closed: something may come to light later.
        Record(ConcernRecordKind.Note, text.Trim(), by, at);
        return Result.Success();
    }

    /// <summary>Records a restriction or takedown made because of it.</summary>
    public void NoteAction(string text, Guid by, DateTimeOffset at) => Record(ConcernRecordKind.Action, text, by, at);

    /// <summary>Brings it to the admins. By the platform (<paramref name="by"/> is null) once nobody has taken it on in time.</summary>
    public Result Escalate(string why, Guid? by, DateTimeOffset at)
    {
        if (Status == ConcernStatus.Closed)
        {
            return Result.Failure(ConcernErrors.Closed);
        }

        EscalatedAt = at;
        Record(ConcernRecordKind.Escalated, why.Trim(), by, at);
        Raise(new ConcernEscalated(Id, at));
        return Result.Success();
    }

    /// <param name="finding">What was found and done. For staff.</param>
    public Result Close(ConcernOutcome outcome, string finding, Guid by, DateTimeOffset at)
    {
        if (Status == ConcernStatus.Closed)
        {
            return Result.Failure(ConcernErrors.Closed);
        }

        (Status, Outcome, ClosedByUserId, ClosedAt) = (ConcernStatus.Closed, outcome, by, at);
        PickedUpAt ??= at;
        AssigneeUserId ??= by;
        Record(ConcernRecordKind.Closed, finding.Trim(), by, at);

        // For one raised from a class, the class tells whoever raised it.
        if (Subject != ConcernSubject.Class)
        {
            Raise(new ConcernClosed(Id, at));
        }

        return Result.Success();
    }

    public Result Reopen(string why, Guid by, DateTimeOffset at)
    {
        if (Status != ConcernStatus.Closed)
        {
            return Result.Failure(ConcernErrors.NotClosed);
        }

        (Status, Outcome, ClosedByUserId, ClosedAt) = (ConcernStatus.InProgress, null, null, null);
        Record(ConcernRecordKind.Reopened, why.Trim(), by, at);
        return Result.Success();
    }

    private void Record(ConcernRecordKind kind, string text, Guid? by, DateTimeOffset at) =>
        _records.Add(new ConcernRecord(Id, kind, text.Length > ConcernRecord.MaxTextLength ? text[..ConcernRecord.MaxTextLength] : text, by, at));
}

public sealed record ConcernRaised(Guid ConcernId, ConcernSeverity Severity, DateTimeOffset At) : DomainEvent(At);

public sealed record ConcernAssigned(Guid ConcernId, Guid ToUserId, DateTimeOffset At) : DomainEvent(At);

public sealed record ConcernEscalated(Guid ConcernId, DateTimeOffset At) : DomainEvent(At);

public sealed record ConcernClosed(Guid ConcernId, DateTimeOffset At) : DomainEvent(At);

public static class ConcernErrors
{
    /// <summary>Also the answer for a concern about the caller, so they can't tell there is one.</summary>
    public static readonly Error NotFound = Error.NotFound("safeguarding.concern_not_found", "There is no such concern.");

    public static readonly Error Closed = Error.Conflict("safeguarding.concern_closed", "This concern is closed. Reopen it first.");

    public static readonly Error NotClosed = Error.Conflict("safeguarding.concern_not_closed", "This concern isn't closed.");

    public static readonly Error AboutThem = Error.Conflict("safeguarding.about_them", "This person can't handle this concern. Choose someone else.");
}
