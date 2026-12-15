using Phronesis.Domain.Common;

namespace Phronesis.Domain.Notifications;

/// <summary>Who an announcement can be for.</summary>
public enum AnnouncementGroup
{
    Learners = 1,

    /// <summary>Parents and guardians with an active link to a learner.</summary>
    Guardians = 2,

    Teachers = 3,

    /// <summary>Everyone with a staff role.</summary>
    Staff = 4,
}

/// <summary>
/// Drafts are being written; scheduled ones go out at <see cref="Announcement.PublishAt"/>; published ones are in the
/// audience's announcements; withdrawn ones are taken down after publishing.
/// </summary>
public enum AnnouncementStatus
{
    Draft = 1,
    Scheduled = 2,
    Published = 3,
    Withdrawn = 4,
}

/// <summary>
/// Who an announcement goes to (P9.2). <paramref name="Groups"/> is required. <paramref name="Grades"/> narrows learners
/// (their grade), guardians (a linked learner's grade) and teachers (grades they are approved to teach).
/// <paramref name="ClassId"/> narrows to one class: learners with a place in it, the guardians who booked for them and its
/// teacher. Grades and a class can't be combined, and neither applies to staff.
/// </summary>
public sealed record AnnouncementAudience(IReadOnlyList<AnnouncementGroup> Groups, IReadOnlyList<int> Grades, Guid? ClassId);

/// <summary>
/// A message from Phronesis to a chosen audience (P9.2). When it is published, everyone in the audience at that moment
/// is recorded as a recipient, told in their inbox (and by email, as they chose for announcements), and their reading
/// it is tracked. Publishing can be scheduled.
/// </summary>
public sealed class Announcement : AggregateRoot
{
    public const int MaxTitleLength = 150;
    public const int MaxBodyLength = 5000;
    public const int MinGrade = 1;
    public const int MaxGrade = 12;

    /// <summary>How far ahead publishing can be scheduled.</summary>
    public static readonly TimeSpan MaxScheduleAhead = TimeSpan.FromDays(90);

    private static readonly Error NotEditable =
        Error.Conflict("announcements.not_editable", "A published or withdrawn announcement can't be changed. Write a new one.");

    private Announcement()
    {
    }

    public string Title { get; private set; } = string.Empty;

    /// <summary>Plain text; blank lines separate paragraphs.</summary>
    public string Body { get; private set; } = string.Empty;

    public IReadOnlyList<AnnouncementGroup> Groups { get; private set; } = [];

    public IReadOnlyList<int> Grades { get; private set; } = [];

    /// <summary>The class offering it is about, when it is for one class.</summary>
    public Guid? ClassId { get; private set; }

    public AnnouncementStatus Status { get; private set; }

    /// <summary>When a scheduled announcement goes out.</summary>
    public DateTimeOffset? PublishAt { get; private set; }

    public DateTimeOffset? PublishedAt { get; private set; }

    /// <summary>After this it is no longer listed; null to keep it listed.</summary>
    public DateTimeOffset? ShowUntil { get; private set; }

    public DateTimeOffset? WithdrawnAt { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public AnnouncementAudience Audience => new(Groups, Grades, ClassId);

    public static Result<Announcement> Create(
        string title, string body, AnnouncementAudience audience, DateTimeOffset? showUntil, Guid createdBy, DateTimeOffset now)
    {
        var announcement = new Announcement { Status = AnnouncementStatus.Draft, CreatedByUserId = createdBy };
        var errors = announcement.Apply(title, body, audience, showUntil, now);
        return errors.Count > 0 ? Result.Failure<Announcement>(new ValidationError(errors)) : announcement;
    }

    /// <summary>Changes a draft or scheduled announcement; a scheduled one stays scheduled.</summary>
    public Result Update(string title, string body, AnnouncementAudience audience, DateTimeOffset? showUntil, DateTimeOffset now)
    {
        if (Status is not (AnnouncementStatus.Draft or AnnouncementStatus.Scheduled))
        {
            return Result.Failure(NotEditable);
        }

        if (Status == AnnouncementStatus.Scheduled && showUntil <= PublishAt)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["showUntil"] = ["Keep it listed until after it is published."],
            }));
        }

        var errors = Apply(title, body, audience, showUntil, now);
        return errors.Count > 0 ? Result.Failure(new ValidationError(errors)) : Result.Success();
    }

    /// <summary>Publishes now (<paramref name="at"/> null or not in the future) or schedules it for <paramref name="at"/>.</summary>
    public Result Publish(DateTimeOffset? at, DateTimeOffset now)
    {
        if (Status is not (AnnouncementStatus.Draft or AnnouncementStatus.Scheduled))
        {
            return Result.Failure(Error.Conflict("announcements.already_published", "This announcement has already been published."));
        }

        if (at is { } when && when > now)
        {
            if (when > now + MaxScheduleAhead)
            {
                return Result.Failure(new ValidationError(new Dictionary<string, string[]>
                {
                    ["publishAt"] = [$"Schedule it at most {MaxScheduleAhead.Days} days ahead."],
                }));
            }

            if (ShowUntil is { } until && until <= when)
            {
                return Result.Failure(new ValidationError(new Dictionary<string, string[]>
                {
                    ["publishAt"] = ["Publish it before the date it stops being listed."],
                }));
            }

            Status = AnnouncementStatus.Scheduled;
            PublishAt = when.ToUniversalTime();
            return Result.Success();
        }

        if (ShowUntil is { } end && end <= now)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]>
            {
                ["showUntil"] = ["The date it stops being listed has passed. Change it first."],
            }));
        }

        GoLive(now);
        return Result.Success();
    }

    /// <summary>Publishes a scheduled announcement once its time has come; false if it isn't due.</summary>
    public bool PublishIfDue(DateTimeOffset now)
    {
        if (Status != AnnouncementStatus.Scheduled || PublishAt > now)
        {
            return false;
        }

        GoLive(now);
        return true;
    }

    /// <summary>A scheduled announcement goes back to draft; a published one is taken down.</summary>
    public Result Withdraw(DateTimeOffset now)
    {
        switch (Status)
        {
            case AnnouncementStatus.Scheduled:
                Status = AnnouncementStatus.Draft;
                PublishAt = null;
                return Result.Success();
            case AnnouncementStatus.Published:
                Status = AnnouncementStatus.Withdrawn;
                WithdrawnAt = now;
                return Result.Success();
            default:
                return Result.Failure(Error.Conflict("announcements.not_withdrawable", "Only a scheduled or published announcement can be withdrawn."));
        }
    }

    /// <summary>Whether people in the audience can see it now.</summary>
    public bool IsShowing(DateTimeOffset now) => Status == AnnouncementStatus.Published && (ShowUntil is null || ShowUntil > now);

    private void GoLive(DateTimeOffset now)
    {
        Status = AnnouncementStatus.Published;
        PublishedAt = now;
        PublishAt ??= now;
        Raise(new AnnouncementPublished(Id, now));
    }

    private Dictionary<string, string[]> Apply(string title, string body, AnnouncementAudience audience, DateTimeOffset? showUntil, DateTimeOffset now)
    {
        var errors = new Dictionary<string, string[]>();
        title = title?.Trim() ?? string.Empty;
        body = body?.Trim() ?? string.Empty;
        if (title.Length == 0 || title.Length > MaxTitleLength)
        {
            errors["title"] = [$"Give a title of up to {MaxTitleLength} characters."];
        }

        if (body.Length == 0 || body.Length > MaxBodyLength)
        {
            errors["body"] = [$"Write the announcement in up to {MaxBodyLength} characters."];
        }

        var groups = audience?.Groups ?? [];
        var grades = audience?.Grades ?? [];
        var classId = audience?.ClassId;
        if (groups.Count == 0 || groups.Any(g => !Enum.IsDefined(g)) || groups.Distinct().Count() != groups.Count)
        {
            errors["groups"] = ["Choose who it is for: learners, guardians, teachers or staff, each once."];
        }
        else if ((grades.Count > 0 || classId is not null) && groups.Contains(AnnouncementGroup.Staff))
        {
            errors["groups"] = ["Grades and classes narrow learners, guardians and teachers; send staff announcements separately."];
        }

        if (grades.Any(g => g is < MinGrade or > MaxGrade) || grades.Distinct().Count() != grades.Count)
        {
            errors["grades"] = [$"Choose grades from {MinGrade} to {MaxGrade}, each once."];
        }
        else if (grades.Count > 0 && classId is not null)
        {
            errors["grades"] = ["Choose grades or a class, not both: a class already has its grade."];
        }

        if (showUntil is { } until && until <= now)
        {
            errors["showUntil"] = ["Choose a date in the future, or leave it empty to keep it listed."];
        }

        if (errors.Count == 0)
        {
            Title = title;
            Body = body;
            Groups = groups.Order().ToList();
            Grades = grades.Order().ToList();
            ClassId = classId;
            ShowUntil = showUntil?.ToUniversalTime();
        }

        return errors;
    }
}

/// <summary>Someone the announcement went to, and when they read it.</summary>
public sealed class AnnouncementRecipient
{
    private AnnouncementRecipient()
    {
    }

    public Guid AnnouncementId { get; private set; }

    public Guid UserId { get; private set; }

    public DateTimeOffset? ReadAt { get; private set; }

    public void MarkRead(DateTimeOffset at) => ReadAt ??= at;
}

public sealed record AnnouncementPublished(Guid AnnouncementId, DateTimeOffset At) : DomainEvent(At);
