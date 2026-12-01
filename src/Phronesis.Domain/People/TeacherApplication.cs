using Phronesis.Domain.Common;

namespace Phronesis.Domain.People;

public enum ApplicationStatus
{
    Draft,
    Submitted,
    UnderReview,
    InterviewScheduled,
    ChangesRequested,
    Approved,
    Rejected,
}

/// <summary>One step in an application's history: what it became, when, who did it and why.</summary>
public sealed class ApplicationHistoryEntry
{
    private ApplicationHistoryEntry()
    {
    }

    internal ApplicationHistoryEntry(ApplicationStatus status, Guid actorUserId, string? note, DateTimeOffset at)
    {
        Id = Guid.CreateVersion7();
        Status = status;
        ActorUserId = actorUserId;
        Note = note;
        At = at;
    }

    public Guid Id { get; private set; }

    public ApplicationStatus Status { get; private set; }

    /// <summary>The applicant, or the reviewer who moved it on.</summary>
    public Guid ActorUserId { get; private set; }

    /// <summary>The reason for changes requested, an approval or a rejection.</summary>
    public string? Note { get; private set; }

    public DateTimeOffset At { get; private set; }
}

public static class ApplicationErrors
{
    public static readonly Error NotEditable = Error.Conflict(
        "people.application_not_editable",
        "Your application is with our reviewers, so it can't be changed right now. We'll let you know if anything needs changing.");

    public static readonly Error WrongStatus = Error.Conflict(
        "people.application_wrong_status",
        "This application has moved on since you opened it. Refresh to see where it is now.");

    public static readonly ValidationError NoteRequired = new(new Dictionary<string, string[]>
    {
        ["note"] = ["Explain the reason, so the applicant knows what to do."],
    });
}

/// <summary>
/// An application to teach (P3.5):
/// Draft → Submitted → Under review → (Interview scheduled) → Changes requested → Approved / Rejected.
/// The applicant edits only while it is a draft or changes are requested; every move is kept in the history.
/// </summary>
public sealed class TeacherApplication : AggregateRoot
{
    public const int MaxNoteLength = 2000;

    private static readonly Dictionary<ApplicationStatus, ApplicationStatus[]> Allowed = new()
    {
        [ApplicationStatus.Draft] = [ApplicationStatus.Submitted],
        [ApplicationStatus.ChangesRequested] = [ApplicationStatus.Submitted],
        [ApplicationStatus.Submitted] = [ApplicationStatus.UnderReview],
        [ApplicationStatus.UnderReview] =
            [ApplicationStatus.InterviewScheduled, ApplicationStatus.ChangesRequested, ApplicationStatus.Approved, ApplicationStatus.Rejected],
        [ApplicationStatus.InterviewScheduled] =
            [ApplicationStatus.ChangesRequested, ApplicationStatus.Approved, ApplicationStatus.Rejected],
        [ApplicationStatus.Approved] = [],
        [ApplicationStatus.Rejected] = [],
    };

    private readonly List<ApplicationHistoryEntry> _history = [];

    private TeacherApplication()
    {
    }

    private TeacherApplication(Guid teacherUserId, DateTimeOffset at)
    {
        TeacherUserId = teacherUserId;
        Status = ApplicationStatus.Draft;
        StartedAt = at;
        _history.Add(new ApplicationHistoryEntry(ApplicationStatus.Draft, teacherUserId, null, at));
    }

    public Guid TeacherUserId { get; private set; }

    public ApplicationStatus Status { get; private set; }

    public DateTimeOffset StartedAt { get; private set; }

    /// <summary>The latest submission (a resubmission after changes moves it on).</summary>
    public DateTimeOffset? SubmittedAt { get; private set; }

    /// <summary>How many times it has been submitted.</summary>
    public int Submissions { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    public IReadOnlyList<ApplicationHistoryEntry> History => _history.AsReadOnly();

    /// <summary>The applicant may change their details and documents.</summary>
    public bool IsEditable => Status is ApplicationStatus.Draft or ApplicationStatus.ChangesRequested;

    /// <summary>Approved or rejected: nothing more happens to it.</summary>
    public bool IsDecided => Status is ApplicationStatus.Approved or ApplicationStatus.Rejected;

    public static TeacherApplication Start(Guid teacherUserId, DateTimeOffset at)
    {
        if (teacherUserId == Guid.Empty)
        {
            throw new ArgumentException("An application belongs to an account.", nameof(teacherUserId));
        }

        return new TeacherApplication(teacherUserId, at);
    }

    /// <summary>The applicant sends it for review. Completeness is checked by the caller first.</summary>
    public Result Submit(DateTimeOffset at)
    {
        var moved = MoveTo(ApplicationStatus.Submitted, TeacherUserId, null, at);
        if (moved.IsSuccess)
        {
            SubmittedAt = at;
            Submissions++;
        }

        return moved;
    }

    public Result StartReview(Guid reviewerId, DateTimeOffset at) => MoveTo(ApplicationStatus.UnderReview, reviewerId, null, at);

    public Result ScheduleInterview(Guid reviewerId, DateTimeOffset at) => MoveTo(ApplicationStatus.InterviewScheduled, reviewerId, null, at);

    public Result RequestChanges(Guid reviewerId, string note, DateTimeOffset at) => MoveTo(ApplicationStatus.ChangesRequested, reviewerId, Required(note), at);

    public Result Approve(Guid reviewerId, string reason, DateTimeOffset at) => Decide(ApplicationStatus.Approved, reviewerId, reason, at);

    public Result Reject(Guid reviewerId, string reason, DateTimeOffset at) => Decide(ApplicationStatus.Rejected, reviewerId, reason, at);

    private Result Decide(ApplicationStatus decision, Guid reviewerId, string reason, DateTimeOffset at)
    {
        var moved = MoveTo(decision, reviewerId, Required(reason), at);
        if (moved.IsSuccess)
        {
            DecidedAt = at;
        }

        return moved;
    }

    private static string? Required(string? note) =>
        string.IsNullOrWhiteSpace(note) ? null : note.Trim()[..Math.Min(note.Trim().Length, MaxNoteLength)];

    private Result MoveTo(ApplicationStatus to, Guid actorUserId, string? note, DateTimeOffset at)
    {
        if (!Allowed[Status].Contains(to))
        {
            return Result.Failure(ApplicationErrors.WrongStatus);
        }

        var needsNote = to is ApplicationStatus.ChangesRequested or ApplicationStatus.Approved or ApplicationStatus.Rejected;
        if (needsNote && note is null)
        {
            return Result.Failure(ApplicationErrors.NoteRequired);
        }

        var from = Status;
        Status = to;
        _history.Add(new ApplicationHistoryEntry(to, actorUserId, note, at));
        Raise(new TeacherApplicationStatusChanged(Id, TeacherUserId, from, to, at));
        return Result.Success();
    }
}

public sealed record TeacherApplicationStatusChanged(
    Guid ApplicationId, Guid TeacherUserId, ApplicationStatus From, ApplicationStatus To, DateTimeOffset At) : DomainEvent(At);
