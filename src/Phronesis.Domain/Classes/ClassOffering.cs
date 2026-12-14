using Phronesis.Domain.Common;

namespace Phronesis.Domain.Classes;

/// <summary>A class for one learner with a teacher they chose, or a group class staff schedule (O-05).</summary>
public enum ClassKind
{
    OneToOne,
    Group,
}

/// <summary>
/// Drafts are being set up; published offerings can be found and booked; archived ones are no longer offered
/// but kept for the bookings and sessions that name them. Unpublishing takes an offering back to draft.
/// </summary>
public enum ClassOfferingStatus
{
    Draft,
    Published,
    Archived,
}

/// <summary>What an offering is about and how it runs: kept together so create and update check the same rules.</summary>
public sealed record ClassTerms(
    string Title, string? Description, int Grade, string SubjectCode, IReadOnlyList<Guid> TopicIds, int Capacity, int DurationMinutes,
    IReadOnlyList<Guid> MaterialIds);

/// <summary>
/// A class people can book (P8.1, decisions §5, O-05): one-to-one with a verified teacher, or a group class of
/// up to <see cref="MaxGroupCapacity"/> learners. It is for one grade and subject, optionally a few sub-strands,
/// runs for a fixed length and may link published library resources as materials. Whether the grade, subject and
/// sub-strands fit the curriculum, whether the teacher may teach them and whether the materials are published is
/// checked by the caller; this keeps the shape of the offering and its status.
/// </summary>
public sealed class ClassOffering : AggregateRoot
{
    public const int MaxTitleLength = 120;
    public const int MaxDescriptionLength = 2000;
    public const int MaxTopics = 5;
    public const int MaxMaterials = 20;
    public const int MaxGroupCapacity = 25;
    public const int MinGroupCapacity = 2;
    public const int MinDurationMinutes = 30;
    public const int MaxDurationMinutes = 180;
    public const int DurationStepMinutes = 15;

    private ClassOffering()
    {
    }

    public ClassKind Kind { get; private set; }

    public string Title { get; private set; } = string.Empty;

    public string? Description { get; private set; }

    public int Grade { get; private set; }

    public string SubjectCode { get; private set; } = string.Empty;

    /// <summary>Sub-strands the class covers, if it is narrower than the subject.</summary>
    public IReadOnlyList<Guid> TopicIds { get; private set; } = [];

    /// <summary>Learners per session: always 1 for a one-to-one class.</summary>
    public int Capacity { get; private set; }

    public int DurationMinutes { get; private set; }

    /// <summary>The teacher who teaches it. A one-to-one class always has one; a group class needs one before it is published.</summary>
    public Guid? TeacherUserId { get; private set; }

    /// <summary>Published library resources linked as materials, in the order shown.</summary>
    public IReadOnlyList<Guid> MaterialIds { get; private set; } = [];

    public ClassOfferingStatus Status { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset? PublishedAt { get; private set; }

    public DateTimeOffset? ArchivedAt { get; private set; }

    public bool IsPublished => Status == ClassOfferingStatus.Published;

    public static Result<ClassOffering> Create(ClassKind kind, ClassTerms terms, Guid? teacherUserId, Guid createdBy)
    {
        ArgumentNullException.ThrowIfNull(terms);
        var errors = new Dictionary<string, string[]>();
        if (!Enum.IsDefined(kind))
        {
            errors["kind"] = ["Choose a one-to-one or a group class."];
        }

        if (kind == ClassKind.OneToOne && teacherUserId is null)
        {
            errors["teacherUserId"] = ["A one-to-one class is with a teacher: choose one."];
        }

        var offering = new ClassOffering { Kind = kind, Status = ClassOfferingStatus.Draft, CreatedByUserId = createdBy, TeacherUserId = teacherUserId };
        foreach (var (key, messages) in offering.Apply(terms))
        {
            errors.TryAdd(key, messages);
        }

        return errors.Count > 0 ? Result.Failure<ClassOffering>(new ValidationError(errors)) : offering;
    }

    /// <summary>Changes what the class is about and how it runs. Not once archived.</summary>
    public Result Update(ClassTerms terms, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(terms);
        if (Status == ClassOfferingStatus.Archived)
        {
            return Result.Failure(Archived);
        }

        var errors = Apply(terms);
        if (errors.Count > 0)
        {
            return Result.Failure(new ValidationError(errors));
        }

        if (IsPublished)
        {
            Raise(new ClassOfferingChanged(Id, at));
        }

        return Result.Success();
    }

    /// <summary>Gives the class to a teacher (the caller has checked they may teach it). A one-to-one class keeps its teacher.</summary>
    public Result AssignTeacher(Guid? teacherUserId, DateTimeOffset at)
    {
        if (Status == ClassOfferingStatus.Archived)
        {
            return Result.Failure(Archived);
        }

        if (teacherUserId == TeacherUserId)
        {
            return Result.Success();
        }

        if (teacherUserId is null && (Kind == ClassKind.OneToOne || IsPublished))
        {
            return Result.Failure(Error.Conflict("classes.teacher_required", Kind == ClassKind.OneToOne
                ? "A one-to-one class is with a teacher."
                : "A published class needs a teacher. Unpublish it first."));
        }

        if (Kind == ClassKind.OneToOne)
        {
            return Result.Failure(Error.Conflict("classes.one_to_one_teacher", "A one-to-one class stays with the teacher learners chose. Archive it instead."));
        }

        var from = TeacherUserId;
        TeacherUserId = teacherUserId;
        Raise(new ClassTeacherAssigned(Id, from, teacherUserId, at));
        return Result.Success();
    }

    /// <summary>Opens it for booking. The caller has checked the teacher, curriculum and materials still hold.</summary>
    public Result Publish(DateTimeOffset at)
    {
        if (Status != ClassOfferingStatus.Draft)
        {
            return Result.Failure(Status == ClassOfferingStatus.Archived
                ? Archived
                : Error.Conflict("classes.offering_published", "This class is already published."));
        }

        if (TeacherUserId is null)
        {
            return Result.Failure(Error.Conflict("classes.teacher_required", "Assign a teacher before publishing the class."));
        }

        Status = ClassOfferingStatus.Published;
        PublishedAt ??= at;
        Raise(new ClassOfferingPublished(Id, Kind, TeacherUserId.Value, at));
        return Result.Success();
    }

    /// <summary>Takes it out of discovery and booking, back to draft.</summary>
    public Result Unpublish(DateTimeOffset at)
    {
        if (Status != ClassOfferingStatus.Published)
        {
            return Result.Failure(Error.Conflict("classes.offering_not_published", "Only a published class can be unpublished."));
        }

        Status = ClassOfferingStatus.Draft;
        Raise(new ClassOfferingWithdrawn(Id, Archived: false, at));
        return Result.Success();
    }

    /// <summary>Stops offering it for good; bookings and sessions that name it keep it.</summary>
    public Result Archive(DateTimeOffset at)
    {
        if (Status == ClassOfferingStatus.Archived)
        {
            return Result.Failure(Archived);
        }

        var wasPublished = IsPublished;
        Status = ClassOfferingStatus.Archived;
        ArchivedAt = at;
        if (wasPublished)
        {
            Raise(new ClassOfferingWithdrawn(Id, Archived: true, at));
        }

        return Result.Success();
    }

    private static readonly Error Archived = Error.Conflict("classes.offering_archived", "This class is archived. Create a new one.");

    private Dictionary<string, string[]> Apply(ClassTerms terms)
    {
        var errors = new Dictionary<string, string[]>();
        var title = terms.Title?.Trim() ?? string.Empty;
        if (title.Length is 0 or > MaxTitleLength)
        {
            errors["title"] = [$"Give the class a title of up to {MaxTitleLength} characters."];
        }

        var description = string.IsNullOrWhiteSpace(terms.Description) ? null : terms.Description.Trim();
        if (description is { Length: > MaxDescriptionLength })
        {
            errors["description"] = [$"Keep the description to {MaxDescriptionLength} characters."];
        }

        var subject = terms.SubjectCode?.Trim().ToLowerInvariant() ?? string.Empty;
        if (subject.Length == 0)
        {
            errors["subjectCode"] = ["Choose the subject."];
        }

        var topics = (terms.TopicIds ?? []).Distinct().ToList();
        if (topics.Count > MaxTopics)
        {
            errors["topicIds"] = [$"Choose up to {MaxTopics} sub-strands, or none for the whole subject."];
        }

        if (Kind == ClassKind.OneToOne && terms.Capacity != 1)
        {
            errors["capacity"] = ["A one-to-one class is for one learner."];
        }
        else if (Kind == ClassKind.Group && terms.Capacity is < MinGroupCapacity or > MaxGroupCapacity)
        {
            errors["capacity"] = [$"A group class has from {MinGroupCapacity} to {MaxGroupCapacity} places."];
        }

        if (terms.DurationMinutes is < MinDurationMinutes or > MaxDurationMinutes || terms.DurationMinutes % DurationStepMinutes != 0)
        {
            errors["durationMinutes"] = [$"A class runs from {MinDurationMinutes} to {MaxDurationMinutes} minutes, in steps of {DurationStepMinutes}."];
        }

        var materials = (terms.MaterialIds ?? []).ToList();
        if (materials.Distinct().Count() != materials.Count)
        {
            errors["materialIds"] = ["A resource is linked twice."];
        }
        else if (materials.Count > MaxMaterials)
        {
            errors["materialIds"] = [$"Link up to {MaxMaterials} resources."];
        }

        if (errors.Count == 0)
        {
            Title = title;
            Description = description;
            Grade = terms.Grade;
            SubjectCode = subject;
            TopicIds = topics.AsReadOnly();
            Capacity = terms.Capacity;
            DurationMinutes = terms.DurationMinutes;
            MaterialIds = materials.AsReadOnly();
        }

        return errors;
    }
}

/// <summary>A class became bookable.</summary>
public sealed record ClassOfferingPublished(Guid OfferingId, ClassKind Kind, Guid TeacherUserId, DateTimeOffset At) : DomainEvent(At);

/// <summary>A published class changed what it covers or how it runs.</summary>
public sealed record ClassOfferingChanged(Guid OfferingId, DateTimeOffset At) : DomainEvent(At);

/// <summary>A group class moved to another teacher (or lost its teacher while a draft).</summary>
public sealed record ClassTeacherAssigned(Guid OfferingId, Guid? FromTeacherUserId, Guid? ToTeacherUserId, DateTimeOffset At) : DomainEvent(At);

/// <summary>A published class stopped being offered: unpublished, or archived for good.</summary>
public sealed record ClassOfferingWithdrawn(Guid OfferingId, bool Archived, DateTimeOffset At) : DomainEvent(At);
