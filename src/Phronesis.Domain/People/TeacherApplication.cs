using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.People;

/// <summary>What a reviewer confirms before approving (the completeness checklist, P3.7).</summary>
public enum ReviewCheck
{
    /// <summary>The ID matches the applicant's name and date of birth.</summary>
    IdentityConfirmed,

    /// <summary>Certificates match the qualifications listed.</summary>
    QualificationsConfirmed,

    /// <summary>The TSC certificate matches the TSC number (only when one was given).</summary>
    TscConfirmed,

    /// <summary>A current certificate of good conduct with nothing of concern.</summary>
    GoodConductConfirmed,

    /// <summary>The grades and subjects chosen fit the qualifications and experience.</summary>
    CompetencesFit,
}

/// <summary>An internal reviewer note. Never shown to the applicant.</summary>
public sealed class ReviewerNote
{
    private ReviewerNote()
    {
    }

    internal ReviewerNote(Guid authorUserId, string text, DateTimeOffset at)
    {
        Id = Guid.CreateVersion7();
        AuthorUserId = authorUserId;
        Text = text;
        At = at;
    }

    public Guid Id { get; private set; }

    public Guid AuthorUserId { get; private set; }

    public string Text { get; private set; } = string.Empty;

    public DateTimeOffset At { get; private set; }
}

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

    public static readonly Error NotAssignedToYou = Error.Conflict(
        "people.application_not_assigned_to_you", "Assign this application to yourself before acting on it.");

    public static readonly Error OwnApplication = Error.Forbidden(
        "people.review_own_application", "You can't review your own application.");

    public static readonly ValidationError InterviewInvalid = new(new Dictionary<string, string[]>
    {
        ["meetLink"] = ["Paste the Google Meet link, e.g. https://meet.google.com/abc-defg-hij."],
    });

    public static readonly ValidationError InterviewInPast = new(new Dictionary<string, string[]>
    {
        ["at"] = ["Choose a time in the future."],
    });

    public static readonly ValidationError NoteEmpty = new(new Dictionary<string, string[]>
    {
        ["text"] = ["Write the note first."],
    });
}

/// <summary>
/// An application to teach (P3.5):
/// Draft → Submitted → Under review → (Interview scheduled) → Changes requested → Approved / Rejected.
/// The applicant edits only while it is a draft or changes are requested; every move is kept in the history.
/// </summary>
public sealed partial class TeacherApplication : AggregateRoot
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
    private readonly List<ReviewerNote> _notes = [];
    private readonly List<string> _checks = [];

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

    /// <summary>The reviewer looking after it. Only they act on it; another reviewer can take it over.</summary>
    public Guid? AssignedReviewerId { get; private set; }

    public DateTimeOffset? AssignedAt { get; private set; }

    public DateTimeOffset? InterviewAt { get; private set; }

    /// <summary>The Google Meet link, entered by hand (D-005). Shown only to the applicant and reviewers.</summary>
    public string? MeetLink { get; private set; }

    public IReadOnlyList<ReviewerNote> Notes => _notes.AsReadOnly();

    /// <summary>The checklist items the reviewer has confirmed.</summary>
    public IReadOnlySet<ReviewCheck> Checks => _checks.Select(Enum.Parse<ReviewCheck>).ToHashSet();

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

    /// <summary>
    /// A reviewer takes the application. A newly submitted one moves to Under review; one already in review
    /// changes hands (another reviewer taking over).
    /// </summary>
    public Result AssignTo(Guid reviewerId, DateTimeOffset at)
    {
        if (reviewerId == TeacherUserId)
        {
            return Result.Failure(ApplicationErrors.OwnApplication);
        }

        if (Status is ApplicationStatus.Draft || IsDecided)
        {
            return Result.Failure(ApplicationErrors.WrongStatus);
        }

        if (Status == ApplicationStatus.Submitted)
        {
            var moved = MoveTo(ApplicationStatus.UnderReview, reviewerId, null, at);
            if (moved.IsFailure)
            {
                return moved;
            }
        }

        if (AssignedReviewerId != reviewerId)
        {
            AssignedReviewerId = reviewerId;
            AssignedAt = at;
            Raise(new TeacherApplicationAssigned(Id, reviewerId, at));
        }

        return Result.Success();
    }

    /// <summary>A resubmitted application goes back into review with the same reviewer.</summary>
    public Result StartReview(Guid reviewerId, DateTimeOffset at) => MoveTo(ApplicationStatus.UnderReview, reviewerId, null, at);

    /// <summary>Invites the applicant to an interview, or moves one already arranged.</summary>
    public Result ScheduleInterview(Guid reviewerId, DateTimeOffset interviewAt, string meetLink, DateTimeOffset now)
    {
        var link = meetLink?.Trim() ?? string.Empty;
        if (!MeetLinkFormat().IsMatch(link))
        {
            return Result.Failure(ApplicationErrors.InterviewInvalid);
        }

        if (interviewAt <= now)
        {
            return Result.Failure(ApplicationErrors.InterviewInPast);
        }

        var rescheduled = Status == ApplicationStatus.InterviewScheduled;
        if (!rescheduled)
        {
            var moved = MoveTo(ApplicationStatus.InterviewScheduled, reviewerId, null, now);
            if (moved.IsFailure)
            {
                return moved;
            }
        }

        // Times arrive in Kenya time from the console; the database keeps instants in UTC.
        InterviewAt = interviewAt.ToUniversalTime();
        MeetLink = link;
        Raise(new TeacherInterviewScheduled(Id, TeacherUserId, InterviewAt.Value, link, rescheduled, now));
        return Result.Success();
    }

    public Result AddNote(Guid authorUserId, string text, DateTimeOffset at)
    {
        var trimmed = Required(text);
        if (trimmed is null)
        {
            return Result.Failure(ApplicationErrors.NoteEmpty);
        }

        _notes.Add(new ReviewerNote(authorUserId, trimmed, at));
        return Result.Success();
    }

    public void SetChecks(IEnumerable<ReviewCheck> checks)
    {
        ArgumentNullException.ThrowIfNull(checks);
        _checks.Clear();
        _checks.AddRange(checks.Distinct().Order().Select(c => c.ToString()));
    }

    /// <summary>The checklist items that apply: the TSC check only when the applicant gave a TSC number.</summary>
    public static IReadOnlyList<ReviewCheck> ChecksFor(TeacherProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Enum.GetValues<ReviewCheck>().Where(c => c != ReviewCheck.TscConfirmed || profile.TscNumber is not null).ToList();
    }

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

    [GeneratedRegex(@"^https://meet\.google\.com/[a-z]{3}-[a-z]{4}-[a-z]{3}(\?[\w=&.-]*)?$")]
    private static partial Regex MeetLinkFormat();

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

public sealed record TeacherApplicationAssigned(Guid ApplicationId, Guid ReviewerId, DateTimeOffset At) : DomainEvent(At);

public sealed record TeacherInterviewScheduled(
    Guid ApplicationId, Guid TeacherUserId, DateTimeOffset InterviewAt, string MeetLink, bool Rescheduled, DateTimeOffset At) : DomainEvent(At);
