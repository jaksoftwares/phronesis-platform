using Phronesis.Domain.Common;

namespace Phronesis.Domain.Classes;

/// <summary>
/// Someone opening a class through the platform (spec §5): the evidence of who turned up, kept for attendance
/// disputes and teacher no-show reports. Every join is kept, so rejoining after a dropped line shows too.
/// </summary>
public sealed class ClassJoin : AggregateRoot
{
    private ClassJoin()
    {
    }

    public Guid SessionId { get; private set; }

    /// <summary>The booking joined through; none for the teacher.</summary>
    public Guid? BookingId { get; private set; }

    public Guid UserId { get; private set; }

    /// <summary>Learner (or the guardian who booked) or Teacher.</summary>
    public BookingParty Party { get; private set; }

    public DateTimeOffset JoinedAt { get; private set; }

    public static ClassJoin Record(Guid sessionId, Guid? bookingId, Guid userId, BookingParty party, DateTimeOffset at) =>
        new() { SessionId = sessionId, BookingId = bookingId, UserId = userId, Party = party, JoinedAt = at };
}

public enum ClassIncidentKind
{
    /// <summary>The learner's side says the teacher didn't hold the class (O-05).</summary>
    TeacherNoShow,

    /// <summary>Something about the class worried the teacher or the learner's side: for safeguarding to look at.</summary>
    Concern,
}

public enum ClassIncidentStatus
{
    Open,

    /// <summary>Staff found it happened; for a teacher no-show, the credits came back.</summary>
    Upheld,

    Dismissed,
}

/// <summary>
/// A class incident flagged to safeguarding (P8.6): a teacher no-show reported by the learner's side, or a concern
/// raised by anyone in the class. The Safeguarding Lead (or an admin) looks into it and upholds or dismisses it.
/// </summary>
public sealed class ClassIncident : AggregateRoot
{
    public const int MaxDescriptionLength = 2000;
    public const int MaxNoteLength = 2000;

    /// <summary>A teacher no-show can be reported this long after the start, when the teacher should have been there.</summary>
    public static readonly TimeSpan NoShowAfter = TimeSpan.FromMinutes(15);

    /// <summary>...and up to this long after the class ends.</summary>
    public static readonly TimeSpan ReportWithin = TimeSpan.FromHours(48);

    private ClassIncident()
    {
    }

    public ClassIncidentKind Kind { get; private set; }

    public ClassIncidentStatus Status { get; private set; }

    public Guid SessionId { get; private set; }

    public Guid OfferingId { get; private set; }

    public Guid TeacherUserId { get; private set; }

    /// <summary>The booking it was raised from, when raised by the learner's side.</summary>
    public Guid? BookingId { get; private set; }

    public Guid RaisedByUserId { get; private set; }

    public BookingParty RaisedBy { get; private set; }

    public string Description { get; private set; } = string.Empty;

    public DateTimeOffset RaisedAt { get; private set; }

    public Guid? ResolvedByUserId { get; private set; }

    public DateTimeOffset? ResolvedAt { get; private set; }

    public string? ResolutionNote { get; private set; }

    public bool IsOpen => Status == ClassIncidentStatus.Open;

    public static Result<ClassIncident> Raise(
        ClassIncidentKind kind, ClassSession session, Guid? bookingId, Guid raisedBy, BookingParty party, string? description, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(session);
        var text = description?.Trim() ?? string.Empty;
        if (text.Length is 0 or > MaxDescriptionLength)
        {
            return Result.Failure<ClassIncident>(new ValidationError(new Dictionary<string, string[]>
            {
                ["description"] = [$"Say what happened, in up to {MaxDescriptionLength} characters."],
            }));
        }

        if (kind == ClassIncidentKind.TeacherNoShow
            && (party != BookingParty.Learner || at < session.StartsAt + NoShowAfter || at > session.EndsAt + ReportWithin))
        {
            return Result.Failure<ClassIncident>(Error.Conflict("classes.no_show_not_open",
                "A missed class can be reported from 15 minutes after its start until 48 hours after it ends."));
        }

        var incident = new ClassIncident
        {
            Kind = kind,
            Status = ClassIncidentStatus.Open,
            SessionId = session.Id,
            OfferingId = session.OfferingId,
            TeacherUserId = session.TeacherUserId,
            BookingId = bookingId,
            RaisedByUserId = raisedBy,
            RaisedBy = party,
            Description = text,
            RaisedAt = at,
        };
        incident.Raise(new ClassIncidentRaised(incident.Id, kind, session.Id, party, at));
        return incident;
    }

    /// <summary>Upholds or dismisses it, with a note for the record (and for the person who raised it).</summary>
    public Result Resolve(bool upheld, Guid by, string? note, DateTimeOffset at)
    {
        if (!IsOpen)
        {
            return Result.Failure(Error.Conflict("classes.incident_resolved", "This incident has already been resolved."));
        }

        var text = note?.Trim() ?? string.Empty;
        if (text.Length is 0 or > MaxNoteLength)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["note"] = [$"Record what you found, in up to {MaxNoteLength} characters."],
            }));
        }

        Status = upheld ? ClassIncidentStatus.Upheld : ClassIncidentStatus.Dismissed;
        ResolvedByUserId = by;
        ResolvedAt = at;
        ResolutionNote = text;
        Raise(new ClassIncidentResolved(Id, Kind, SessionId, upheld, at));
        return Result.Success();
    }
}

public sealed record ClassIncidentRaised(Guid IncidentId, ClassIncidentKind Kind, Guid SessionId, BookingParty RaisedBy, DateTimeOffset At) : DomainEvent(At);

public sealed record ClassIncidentResolved(Guid IncidentId, ClassIncidentKind Kind, Guid SessionId, bool Upheld, DateTimeOffset At) : DomainEvent(At);
