using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.Content;

/// <summary>What kind of learning material a resource is. Past papers, notes, videos and the rest are all resources (database spec, M11).</summary>
public enum ResourceType
{
    Notes,
    PastPaper,
    TopicalQuestions,
    Exercise,
    Exam,
    MarkingScheme,
    Video,
    Animation,
    ClassMaterial,
    TeacherResource,
}

/// <summary>
/// Where a resource's latest version is in its life (P5.2). A published resource whose next version is being
/// written or reviewed shows that version's state; its live version stays published meanwhile.
/// </summary>
public enum ResourceStatus
{
    /// <summary>Being written; only its author and content staff see it.</summary>
    Draft,

    /// <summary>Sent for review, waiting for a reviewer.</summary>
    Submitted,

    /// <summary>A reviewer is checking it.</summary>
    InReview,

    /// <summary>The reviewer asked the author for changes; the author edits and submits again.</summary>
    ChangesRequested,

    /// <summary>Passed review; waiting to be published or scheduled.</summary>
    Approved,

    /// <summary>Will be published at a set time.</summary>
    Scheduled,

    /// <summary>Live.</summary>
    Published,

    /// <summary>Turned down in review. Final for that version.</summary>
    Rejected,

    /// <summary>Withdrawn. Kept, never deleted, so references and history stay meaningful.</summary>
    Archived,
}

/// <summary>The state of one version.</summary>
public enum VersionStatus
{
    Draft,
    Submitted,
    InReview,
    ChangesRequested,
    Approved,
    Scheduled,
    Published,

    /// <summary>Was live; a newer version replaced it.</summary>
    Superseded,

    Rejected,
}

/// <summary>What a reviewer confirms before approving a version.</summary>
public enum ContentCheck
{
    /// <summary>It fits the grades, subjects, sub-strands and learning outcomes it is classified under.</summary>
    CurriculumFit,

    /// <summary>Facts, working and answers are correct.</summary>
    Accuracy,

    /// <summary>Clear language, right for the learners' age and level.</summary>
    Language,

    /// <summary>The licence is right and nothing is used without permission.</summary>
    Rights,

    /// <summary>Nothing unsafe, harmful or inappropriate for children.</summary>
    Safeguarding,
}

/// <summary>What a comment in the review conversation records.</summary>
public enum CommentKind
{
    Comment,
    ChangesRequested,
    Approved,
    Rejected,
}

/// <summary>Who may open a published resource (D-026).</summary>
public enum AccessLevel
{
    /// <summary>Needs an entitlement (a plan, Phase 7). Without one, only the preview opens.</summary>
    Premium,

    /// <summary>Open to everyone: the one sample per topic.</summary>
    Free,

    /// <summary>For Phronesis staff only; never shown to learners.</summary>
    StaffOnly,
}

/// <summary>Where a video is at the video service (D-028).</summary>
public enum VideoState
{
    /// <summary>Created at the video service; the author's browser is uploading it.</summary>
    Uploading,

    /// <summary>Uploaded; the service is converting it into the sizes learners stream.</summary>
    Processing,

    /// <summary>Ready to play.</summary>
    Ready,

    /// <summary>The service couldn't process it; it must be uploaded again.</summary>
    Failed,
}

/// <summary>Which of a version's videos: the lesson itself, or the short clip anyone may watch of a premium one.</summary>
public enum VideoKind
{
    Main,
    Preview,
}

/// <summary>How a resource's file was opened.</summary>
public enum FileAccessMode
{
    /// <summary>The whole document, shown in the browser.</summary>
    View,

    /// <summary>Only the opening pages, for anyone (D-026).</summary>
    Preview,

    /// <summary>The whole document saved to the device (worksheets only, D-026).</summary>
    Download,
}

/// <summary>A version's document: a PDF in private storage. Learners only ever receive watermarked copies.</summary>
public sealed record ResourceFile(string Key, string Name, long SizeBytes, string Sha256, int Pages)
{
    public const int MaxNameLength = 200;
}

/// <summary>A record of someone opening a resource's file: who, which version, how, when and from where.</summary>
public sealed class ResourceFileAccess : Entity
{
    private ResourceFileAccess()
    {
    }

    public Guid ResourceId { get; private set; }

    public int VersionNumber { get; private set; }

    /// <summary>Null for someone not signed in (previews of premium resources, free samples).</summary>
    public Guid? UserId { get; private set; }

    public FileAccessMode Mode { get; private set; }

    /// <summary>Pages sent, for previews.</summary>
    public int? Pages { get; private set; }

    public string? IpAddress { get; private set; }

    public DateTimeOffset At { get; private set; }

    public static ResourceFileAccess Record(Guid resourceId, int version, Guid? userId, FileAccessMode mode, int? pages, string? ipAddress, DateTimeOffset at) =>
        new() { ResourceId = resourceId, VersionNumber = version, UserId = userId, Mode = mode, Pages = pages, IpAddress = ipAddress, At = at };
}

/// <summary>Where an exam paper comes from (P5.7).</summary>
public enum ExamKind
{
    /// <summary>A national examination paper from an earlier year.</summary>
    PastPaper,
    Mock,
    EndOfTerm,
    Opener,

    /// <summary>Set by a county or a zone.</summary>
    CountyOrZonal,
    PhronesisOriginal,
}

/// <summary>An exam paper's details: what exam it is and how it is sat. Grade and subject come from the classification.</summary>
public sealed record ExamDetails(ExamKind Kind, int Year, int? Term, int? PaperNumber, int DurationMinutes, int TotalMarks, string? Source)
{
    public const int FirstYear = 1990;
    public const int MaxSourceLength = 120;

    public static Result<ExamDetails> Create(ExamKind kind, int year, int? term, int? paperNumber, int durationMinutes, int totalMarks, string? source, DateTimeOffset now)
    {
        var errors = new Dictionary<string, string[]>();
        var src = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        if (!Enum.IsDefined(kind))
        {
            errors["kind"] = ["Choose what kind of exam this is."];
        }

        if (year < FirstYear || year > now.Year + 1)
        {
            errors["year"] = [$"Enter the year the exam was set, from {FirstYear} to {now.Year + 1}."];
        }

        if (term is < 1 or > 3)
        {
            errors["term"] = ["Choose term 1, 2 or 3, or leave it blank."];
        }

        if (paperNumber is < 1 or > 9)
        {
            errors["paperNumber"] = ["Enter the paper number, from 1 to 9, or leave it blank."];
        }

        if (durationMinutes is < 10 or > 360)
        {
            errors["durationMinutes"] = ["Enter how long the paper takes, from 10 to 360 minutes."];
        }

        if (totalMarks is < 1 or > 1000)
        {
            errors["totalMarks"] = ["Enter the total marks, from 1 to 1,000."];
        }

        if (src is { Length: > MaxSourceLength })
        {
            errors["source"] = [$"Keep the source to {MaxSourceLength} characters."];
        }
        else if (src is null && kind is ExamKind.CountyOrZonal or ExamKind.Mock)
        {
            errors["source"] = ["Say who set the paper, e.g. Nakuru County or Kiambu Zone."];
        }

        return errors.Count > 0
            ? Result.Failure<ExamDetails>(new ValidationError(errors))
            : new ExamDetails(kind, year, term, paperNumber, durationMinutes, totalMarks, src);
    }
}

/// <summary>Proof of the right to use a resource, e.g. a signed permission letter (O-18). Kept privately; only content staff open it.</summary>
public sealed record RightsEvidence(string Key, string Name, string ContentType, DateTimeOffset UploadedAt, Guid UploadedBy);

/// <summary>On what terms Phronesis uses a resource (D-026).</summary>
public enum LicenceType
{
    /// <summary>Made by Phronesis; Phronesis holds the rights.</summary>
    PhronesisOriginal,

    /// <summary>A teacher's own work: the teacher keeps ownership and licenses it to Phronesis under the teacher agreement.</summary>
    ContributorLicence,

    /// <summary>Someone else's work used with their written permission; the reference identifies that permission.</summary>
    ThirdPartyLicence,

    /// <summary>Published under an open licence (e.g. CC BY 4.0); the reference names the licence.</summary>
    OpenLicence,
}

/// <summary>Who holds the rights to a resource and on what terms Phronesis uses it.</summary>
public sealed record ResourceLicence(LicenceType Type, string RightsHolder, string? Reference, DateOnly? ExpiresOn)
{
    public const int MaxRightsHolderLength = 200;
    public const int MaxReferenceLength = 300;

    public static Result<ResourceLicence> Create(LicenceType type, string? rightsHolder, string? reference, DateOnly? expiresOn)
    {
        var errors = new Dictionary<string, string[]>();
        var holder = rightsHolder?.Trim() ?? string.Empty;
        var refText = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim();
        if (!Enum.IsDefined(type))
        {
            errors["type"] = ["Choose how Phronesis may use this resource."];
        }

        if (holder.Length is 0 or > MaxRightsHolderLength)
        {
            errors["rightsHolder"] = [$"Enter who holds the rights, in up to {MaxRightsHolderLength} characters."];
        }

        if (refText is { Length: > MaxReferenceLength })
        {
            errors["reference"] = [$"Keep the reference to {MaxReferenceLength} characters."];
        }
        else if (refText is null && type is LicenceType.ThirdPartyLicence)
        {
            errors["reference"] = ["Identify the written permission, e.g. the letter's date and who signed it."];
        }
        else if (refText is null && type is LicenceType.OpenLicence)
        {
            errors["reference"] = ["Name the licence, e.g. CC BY 4.0."];
        }

        return errors.Count > 0
            ? Result.Failure<ResourceLicence>(new ValidationError(errors))
            : new ResourceLicence(type, holder, refText, expiresOn);
    }
}

/// <summary>
/// One version of a resource and its review. On submission the version keeps a copy of the resource's
/// description and classification, so what was reviewed is exactly what is published. Files and text arrive
/// with media (P5.4).
/// </summary>
public sealed class ResourceVersion : Entity
{
    public const int MaxChangeNoteLength = 500;

    private readonly List<string> _checks = [];
    private readonly List<int> _grades = [];
    private readonly List<string> _subjectCodes = [];
    private readonly List<Guid> _topicIds = [];
    private readonly List<Guid> _objectiveIds = [];
    private readonly List<string> _tags = [];

    private ResourceVersion()
    {
    }

    public Guid ResourceId { get; private set; }

    public int Number { get; private set; }

    public VersionStatus Status { get; private set; }

    /// <summary>What changed in this version, in the author's words.</summary>
    public string? ChangeNote { get; private set; }

    public Guid CreatedBy { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? SubmittedAt { get; private set; }

    public Guid? ReviewerUserId { get; private set; }

    public DateTimeOffset? ReviewStartedAt { get; private set; }

    public Guid? DecidedBy { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    public DateTimeOffset? ScheduledFor { get; private set; }

    public Guid? ScheduledBy { get; private set; }

    public Guid? PublishedBy { get; private set; }

    public DateTimeOffset? PublishedAt { get; private set; }

    public IReadOnlySet<ContentCheck> Checks => _checks.Select(Enum.Parse<ContentCheck>).ToHashSet();

    // ---- the version's document (null until uploaded)

    public string? FileKey { get; private set; }

    public string? FileName { get; private set; }

    public long? FileSizeBytes { get; private set; }

    public string? FileSha256 { get; private set; }

    public int? FilePages { get; private set; }

    public DateTimeOffset? FileUploadedAt { get; private set; }

    public ResourceFile? File => FileKey is null ? null : new ResourceFile(FileKey, FileName!, FileSizeBytes!.Value, FileSha256!, FilePages!.Value);

    // ---- videos and animations (null until an upload starts)

    /// <summary>The lesson video's ID at the video service.</summary>
    public string? VideoId { get; private set; }

    public VideoState? VideoState { get; private set; }

    public int? VideoSeconds { get; private set; }

    /// <summary>A short clip anyone may watch of a premium video. The full video is never sent to them.</summary>
    public string? PreviewVideoId { get; private set; }

    public VideoState? PreviewVideoState { get; private set; }

    public int? PreviewVideoSeconds { get; private set; }

    /// <summary>The length of a ready preview clip, or null when there is none to show.</summary>
    public int? PreviewClipSeconds => PreviewVideoState == Content.VideoState.Ready ? PreviewVideoSeconds : null;

    // ---- the copy taken at submission (null until first submitted)

    public ResourceType? Type { get; private set; }

    public string? Title { get; private set; }

    public string? Description { get; private set; }

    public IReadOnlyList<int> Grades => _grades.AsReadOnly();

    public IReadOnlyList<string> SubjectCodes => _subjectCodes.AsReadOnly();

    public IReadOnlyList<Guid> TopicIds => _topicIds.AsReadOnly();

    public IReadOnlyList<Guid> ObjectiveIds => _objectiveIds.AsReadOnly();

    public IReadOnlyList<string> Tags => _tags.AsReadOnly();

    internal static ResourceVersion Start(Guid resourceId, int number, Guid by, DateTimeOffset at) =>
        new() { ResourceId = resourceId, Number = number, Status = VersionStatus.Draft, CreatedBy = by, CreatedAt = at };

    internal void StartVideo(VideoKind kind, string videoId)
    {
        if (kind == VideoKind.Main)
        {
            (VideoId, VideoState, VideoSeconds) = (videoId, Content.VideoState.Uploading, null);
        }
        else
        {
            (PreviewVideoId, PreviewVideoState, PreviewVideoSeconds) = (videoId, Content.VideoState.Uploading, null);
        }
    }

    internal void CopyVideosFrom(ResourceVersion other)
    {
        (VideoId, VideoState, VideoSeconds) = (other.VideoId, other.VideoState, other.VideoSeconds);
        (PreviewVideoId, PreviewVideoState, PreviewVideoSeconds) = (other.PreviewVideoId, other.PreviewVideoState, other.PreviewVideoSeconds);
    }

    /// <summary>Records what the video service reports for one of this version's videos. True if it was this version's.</summary>
    internal bool SetVideoState(string videoId, VideoState state, int? seconds)
    {
        var changed = false;
        if (VideoId == videoId)
        {
            (VideoState, VideoSeconds) = (state, seconds ?? VideoSeconds);
            changed = true;
        }

        if (PreviewVideoId == videoId)
        {
            (PreviewVideoState, PreviewVideoSeconds) = (state, seconds ?? PreviewVideoSeconds);
            changed = true;
        }

        return changed;
    }

    internal void Attach(ResourceFile file, DateTimeOffset at)
    {
        FileKey = file.Key;
        FileName = file.Name;
        FileSizeBytes = file.SizeBytes;
        FileSha256 = file.Sha256;
        FilePages = file.Pages;
        FileUploadedAt = at;
    }

    /// <summary>For an online assessment: the frozen assessment version this version was sent for review with.</summary>
    public int? AssessmentVersion { get; private set; }

    internal void Submit(Resource from, string? changeNote, DateTimeOffset at, int? assessmentVersion)
    {
        AssessmentVersion = assessmentVersion;
        Status = VersionStatus.Submitted;
        ChangeNote = changeNote;
        SubmittedAt = at;
        ReviewerUserId = null;
        ReviewStartedAt = null;
        _checks.Clear();
        Type = from.Type;
        Title = from.Title;
        Description = from.Description;
        Replace(_grades, from.Grades);
        Replace(_subjectCodes, from.SubjectCodes);
        Replace(_topicIds, from.TopicIds);
        Replace(_objectiveIds, from.ObjectiveIds);
        Replace(_tags, from.Tags);
    }

    internal void StartReview(Guid reviewer, DateTimeOffset at)
    {
        Status = VersionStatus.InReview;
        ReviewerUserId = reviewer;
        ReviewStartedAt = at;
    }

    internal void SetChecks(IEnumerable<ContentCheck> checks) => Replace(_checks, checks.Distinct().Order().Select(c => c.ToString()));

    internal void Decide(VersionStatus outcome, Guid by, DateTimeOffset at)
    {
        Status = outcome;
        DecidedBy = by;
        DecidedAt = at;
    }

    internal void Back(VersionStatus status) => Status = status;

    internal void Schedule(Guid by, DateTimeOffset when)
    {
        Status = VersionStatus.Scheduled;
        ScheduledBy = by;
        ScheduledFor = when;
    }

    internal void Unschedule()
    {
        Status = VersionStatus.Approved;
        ScheduledBy = null;
        ScheduledFor = null;
    }

    internal void Publish(Guid by, DateTimeOffset at)
    {
        Status = VersionStatus.Published;
        PublishedBy = by;
        PublishedAt = at;
    }

    internal void Supersede() => Status = VersionStatus.Superseded;

    private static void Replace<T>(List<T> list, IEnumerable<T> items)
    {
        var copy = items.ToList();
        list.Clear();
        list.AddRange(copy);
    }
}

/// <summary>A message in a resource's review conversation, between its author and reviewers. Replies point to the comment they answer.</summary>
public sealed class ResourceComment : Entity
{
    public const int MaxBodyLength = 4000;

    private ResourceComment()
    {
    }

    public Guid ResourceId { get; private set; }

    public int VersionNumber { get; private set; }

    public Guid AuthorUserId { get; private set; }

    public CommentKind Kind { get; private set; }

    public string Body { get; private set; } = string.Empty;

    public Guid? ReplyToId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    internal static ResourceComment Create(Guid resourceId, int version, Guid by, CommentKind kind, string body, Guid? replyTo, DateTimeOffset at) =>
        new() { ResourceId = resourceId, VersionNumber = version, AuthorUserId = by, Kind = kind, Body = body, ReplyToId = replyTo, CreatedAt = at };
}

/// <summary>Staff took a published resource down (P10.5), or decided what becomes of one they took down.</summary>
public sealed record ResourceTakedownChanged(Guid ResourceId, TakedownStage Stage, DateTimeOffset At) : DomainEvent(At);

public enum TakedownStage
{
    /// <summary>Hidden while staff look into it.</summary>
    TakenDown = 1,

    Restored,

    /// <summary>Withdrawn for good.</summary>
    Withdrawn,
}

/// <param name="Reason">The author reads it.</param>
/// <param name="Final">Withdrawn for good, so it can't be restored.</param>
public sealed record ResourceTakedown(DateTimeOffset At, Guid By, string Reason, bool Final)
{
    public const int MaxReasonLength = 500;
}

/// <summary>A version went live: learners can now find it.</summary>
public sealed record ResourcePublished(Guid ResourceId, int Version, Guid PublishedBy, DateTimeOffset At) : DomainEvent(At);

/// <summary>A reviewer decided on a version: changes requested, approved or rejected. The author is told.</summary>
public sealed record ResourceReviewDecided(Guid ResourceId, int Version, VersionStatus Outcome, Guid ReviewerUserId, DateTimeOffset At) : DomainEvent(At);

/// <summary>
/// A learning resource: what it is, who made it, where it sits in the curriculum, on what terms Phronesis uses
/// it, and its versions through review and publishing. The fields here are the working copy the author edits;
/// each version keeps the copy it was reviewed with, and learners see the live version's copy.
/// Curriculum references are stored as grade numbers, subject codes and sub-strand and learning-outcome IDs;
/// the application checks them against the curriculum, since modules don't reference each other's types.
/// </summary>
public sealed partial class Resource : AggregateRoot
{
    public const int MaxTitleLength = 200;
    public const int MaxDescriptionLength = 2000;
    public const int MaxGrades = 6;
    public const int MaxSubjects = 10;
    public const int MaxTopics = 50;
    public const int MaxObjectives = 100;
    public const int MaxTags = 20;
    public const int MaxTagLength = 40;

    private readonly List<int> _grades = [];
    private readonly List<string> _subjectCodes = [];
    private readonly List<Guid> _topicIds = [];
    private readonly List<Guid> _objectiveIds = [];
    private readonly List<string> _tags = [];
    private readonly List<ResourceVersion> _versions = [];
    private readonly List<ResourceComment> _comments = [];

    private Resource()
    {
    }

    /// <summary>A sequential number given by the database when the resource is first saved; shown as <see cref="Reference"/>.</summary>
    public int Number { get; private set; }

    /// <summary>The reference people quote, e.g. <c>R000042</c>. Empty until the resource is saved.</summary>
    public string Reference => Number > 0 ? $"R{Number:D6}" : string.Empty;

    public ResourceType Type { get; private set; }

    public string Title { get; private set; } = string.Empty;

    public string? Description { get; private set; }

    public Guid AuthorUserId { get; private set; }

    public ResourceStatus Status { get; private set; }

    /// <summary>The version learners see; null until first published.</summary>
    public int? PublishedVersion { get; private set; }

    public DateTimeOffset? ArchivedAt { get; private set; }

    /// <summary>When content staff featured it in the library; null when not featured.</summary>
    public DateTimeOffset? FeaturedAt { get; private set; }

    // ---- taken down by staff (P10.5)

    public DateTimeOffset? TakenDownAt { get; private set; }

    public Guid? TakenDownBy { get; private set; }

    public string? TakedownReason { get; private set; }

    /// <summary>Where it stood before, to restore it to.</summary>
    public ResourceStatus? TakenDownFrom { get; private set; }

    public bool TakedownIsFinal { get; private set; }

    /// <summary>Set while it is taken down, and for good once withdrawn. Nobody can open it then, people who bought it included.</summary>
    public ResourceTakedown? TakedownDetails => TakenDownAt is { } at ? new ResourceTakedown(at, TakenDownBy!.Value, TakedownReason!, TakedownIsFinal) : null;

    // ---- exam papers (past papers and exams)

    public ExamKind? ExamKind { get; private set; }

    public int? ExamYear { get; private set; }

    public int? ExamTerm { get; private set; }

    public int? ExamPaperNumber { get; private set; }

    public int? ExamDurationMinutes { get; private set; }

    public int? ExamTotalMarks { get; private set; }

    public string? ExamSource { get; private set; }

    public ExamDetails? Exam => ExamKind is { } kind
        ? new ExamDetails(kind, ExamYear!.Value, ExamTerm, ExamPaperNumber, ExamDurationMinutes!.Value, ExamTotalMarks!.Value, ExamSource)
        : null;

    /// <summary>The paper's marking scheme: a separate resource of type marking scheme, always restricted.</summary>
    public Guid? MarkingSchemeId { get; private set; }

    public string? RightsEvidenceKey { get; private set; }

    public string? RightsEvidenceName { get; private set; }

    public string? RightsEvidenceContentType { get; private set; }

    public DateTimeOffset? RightsEvidenceUploadedAt { get; private set; }

    public Guid? RightsEvidenceUploadedBy { get; private set; }

    public RightsEvidence? Evidence => RightsEvidenceKey is null
        ? null
        : new RightsEvidence(RightsEvidenceKey, RightsEvidenceName!, RightsEvidenceContentType!, RightsEvidenceUploadedAt!.Value, RightsEvidenceUploadedBy!.Value);

    public const int MaxPreviewPages = 20;

    /// <summary>The longest preview clip of a premium video.</summary>
    public const int MaxPreviewClipSeconds = 180;

    /// <summary>Notes show their first pages free to everyone (D-026).</summary>
    public const int DefaultNotesPreviewPages = 2;

    public AccessLevel Access { get; private set; }

    /// <summary>For premium documents: how many opening pages anyone may see.</summary>
    public int? PreviewPages { get; private set; }

    public LicenceType LicenceType { get; private set; }

    public string RightsHolder { get; private set; } = string.Empty;

    public string? LicenceReference { get; private set; }

    public DateOnly? LicenceExpiresOn { get; private set; }

    public ResourceLicence Licence => new(LicenceType, RightsHolder, LicenceReference, LicenceExpiresOn);

    public IReadOnlyList<int> Grades => _grades.AsReadOnly();

    public IReadOnlyList<string> SubjectCodes => _subjectCodes.AsReadOnly();

    /// <summary>Sub-strands (topics) the resource covers.</summary>
    public IReadOnlyList<Guid> TopicIds => _topicIds.AsReadOnly();

    /// <summary>Learning outcomes the resource addresses.</summary>
    public IReadOnlyList<Guid> ObjectiveIds => _objectiveIds.AsReadOnly();

    public IReadOnlyList<string> Tags => _tags.AsReadOnly();

    public IReadOnlyList<ResourceVersion> Versions => _versions.AsReadOnly();

    public IReadOnlyList<ResourceComment> Comments => _comments.AsReadOnly();

    /// <summary>The newest version: the one being written, reviewed or (if nothing newer) live.</summary>
    public ResourceVersion Working => _versions.MaxBy(v => v.Number)!;

    /// <summary>The author may change it: a draft, or a version sent back for changes.</summary>
    public bool IsEditable => Status is ResourceStatus.Draft or ResourceStatus.ChangesRequested;

    public static Result<Resource> Draft(Guid authorUserId, ResourceType type, string? title, string? description, ResourceLicence licence, DateTimeOffset at)
    {
        if (authorUserId == Guid.Empty)
        {
            throw new ArgumentException("A resource has an author.", nameof(authorUserId));
        }

        ArgumentNullException.ThrowIfNull(licence);
        var resource = new Resource { AuthorUserId = authorUserId, Status = ResourceStatus.Draft };
        var described = resource.Describe(type, title, description);
        if (described.IsFailure)
        {
            return described.Error;
        }

        resource.ApplyLicence(licence);
        resource.Access = type == ResourceType.MarkingScheme ? AccessLevel.StaffOnly : AccessLevel.Premium;
        resource.PreviewPages = type == ResourceType.Notes ? DefaultNotesPreviewPages : null;
        resource._versions.Add(ResourceVersion.Start(resource.Id, 1, authorUserId, at));
        return resource;
    }

    public Result Describe(ResourceType type, string? title, string? description)
    {
        if (!IsEditable)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        var errors = new Dictionary<string, string[]>();
        var t = title?.Trim() ?? string.Empty;
        var d = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (!Enum.IsDefined(type))
        {
            errors["type"] = ["Choose what kind of resource this is."];
        }
        else if (AssessmentId is not null && type != Type)
        {
            // The kind follows the assessment's kind (topical questions or exam) and is set when it is created.
            errors["type"] = ["An online assessment's resource keeps its kind."];
        }

        if (t.Length is 0 or > MaxTitleLength)
        {
            errors["title"] = [$"Enter a title of up to {MaxTitleLength} characters."];
        }

        if (d is { Length: > MaxDescriptionLength })
        {
            errors["description"] = [$"Keep the description to {MaxDescriptionLength} characters."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure(new ValidationError(errors));
        }

        Type = type;
        Title = t;
        Description = d;
        if (type == ResourceType.MarkingScheme)
        {
            // Marking schemes are always restricted (released on request in Phase 7).
            (Access, PreviewPages) = (AccessLevel.StaffOnly, null);
        }

        return Result.Success();
    }

    /// <summary>
    /// Replaces the classification and tags. Checks sizes and formats only; whether the grades, subjects,
    /// topics and outcomes exist and fit together is checked against the curriculum by the caller.
    /// </summary>
    public Result Classify(IEnumerable<int> grades, IEnumerable<string> subjectCodes, IEnumerable<Guid> topicIds, IEnumerable<Guid> objectiveIds, IEnumerable<string> tags)
    {
        if (!IsEditable)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        var g = grades.Distinct().Order().ToList();
        var s = subjectCodes.Select(c => c?.Trim() ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
        var t = topicIds.Distinct().ToList();
        var o = objectiveIds.Distinct().ToList();
        var tagList = tags.Select(NormalizeTag).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();

        var errors = new Dictionary<string, string[]>();
        if (g.Count > MaxGrades)
        {
            errors["grades"] = [$"Choose up to {MaxGrades} grades."];
        }

        if (s.Count > MaxSubjects)
        {
            errors["subjects"] = [$"Choose up to {MaxSubjects} subjects."];
        }

        if (t.Count > MaxTopics || t.Contains(Guid.Empty))
        {
            errors["topics"] = [$"Choose up to {MaxTopics} sub-strands."];
        }

        if (o.Count > MaxObjectives || o.Contains(Guid.Empty))
        {
            errors["objectives"] = [$"Choose up to {MaxObjectives} learning outcomes."];
        }

        if (tagList.Count > MaxTags || tagList.Any(x => x.Length > MaxTagLength || !TagFormat().IsMatch(x)))
        {
            errors["tags"] = [$"Use up to {MaxTags} tags of up to {MaxTagLength} letters, digits, spaces or hyphens."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure(new ValidationError(errors));
        }

        Replace(_grades, g);
        Replace(_subjectCodes, s);
        Replace(_topicIds, t);
        Replace(_objectiveIds, o);
        Replace(_tags, tagList);
        return Result.Success();
    }

    /// <summary>
    /// Sets who may open the resource and how many opening pages of a premium document anyone may see. Content staff
    /// decide this; it takes effect at once, without review. Premium videos preview through their preview clip, which
    /// is reviewed with the version. Free and staff-only resources have no preview: they open in full or not at all.
    /// Whether a free resource is its topics' only sample is checked by the caller.
    /// </summary>
    public Result SetAccess(AccessLevel access, int? previewPages)
    {
        if (Status == ResourceStatus.Archived)
        {
            return Result.Failure(ResourceErrors.WrongState("is archived"));
        }

        var errors = new Dictionary<string, string[]>();
        if (!Enum.IsDefined(access))
        {
            errors["access"] = ["Choose free, premium or staff only."];
        }
        else if (Type == ResourceType.MarkingScheme && access != AccessLevel.StaffOnly)
        {
            errors["access"] = ["Marking schemes stay staff only. They are released to buyers on request (Phase 7)."];
        }

        if (previewPages is < 1 or > MaxPreviewPages)
        {
            errors["previewPages"] = [$"Preview from 1 to {MaxPreviewPages} pages, or none."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure(new ValidationError(errors));
        }

        Access = access;
        PreviewPages = access == AccessLevel.Premium ? previewPages : null;
        return Result.Success();
    }

    /// <summary>Past papers and exams carry exam details (P5.7).</summary>
    public static bool IsExamPaper(ResourceType type) => type is ResourceType.PastPaper or ResourceType.Exam;

    /// <summary>Records an exam paper's details. Part of the working copy, so they change only while the author may edit.</summary>
    public Result SetExam(ExamDetails exam)
    {
        ArgumentNullException.ThrowIfNull(exam);
        if (!IsEditable)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        if (!IsExamPaper(Type))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["kind"] = ["Only past papers and exams have exam details."] }));
        }

        (ExamKind, ExamYear, ExamTerm, ExamPaperNumber, ExamDurationMinutes, ExamTotalMarks, ExamSource) =
            (exam.Kind, exam.Year, exam.Term, exam.PaperNumber, exam.DurationMinutes, exam.TotalMarks, exam.Source);
        return Result.Success();
    }

    /// <summary>Links (or unlinks) the paper's marking scheme. The caller checks the scheme is a marking scheme resource.</summary>
    public Result LinkMarkingScheme(Guid? markingSchemeId)
    {
        if (Status == ResourceStatus.Archived)
        {
            return Result.Failure(ResourceErrors.WrongState("is archived"));
        }

        if (!IsExamPaper(Type))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["markingSchemeId"] = ["Only past papers and exams have a marking scheme."] }));
        }

        if (markingSchemeId == Id)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["markingSchemeId"] = ["A paper can't be its own marking scheme."] }));
        }

        MarkingSchemeId = markingSchemeId;
        return Result.Success();
    }

    /// <summary>Attaches proof of the right to use the resource, replacing earlier proof.</summary>
    public void AttachRightsEvidence(RightsEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        (RightsEvidenceKey, RightsEvidenceName, RightsEvidenceContentType, RightsEvidenceUploadedAt, RightsEvidenceUploadedBy) =
            (evidence.Key, evidence.Name, evidence.ContentType, evidence.UploadedAt, evidence.UploadedBy);
    }

    /// <summary>Features the resource in the library (it shows there once published), or stops featuring it.</summary>
    public Result SetFeatured(bool featured, DateTimeOffset at)
    {
        if (Status == ResourceStatus.Archived)
        {
            return Result.Failure(ResourceErrors.WrongState("is archived"));
        }

        FeaturedAt = featured ? FeaturedAt ?? at : null;
        return Result.Success();
    }

    /// <summary>The sub-strands learners see the resource under: the live version's, or the working copy's before it is published.</summary>
    public IReadOnlyList<Guid> LiveTopicIds => PublishedVersion is { } live ? _versions.Single(v => v.Number == live).TopicIds : TopicIds;

    public Result SetLicence(ResourceLicence licence)
    {
        ArgumentNullException.ThrowIfNull(licence);
        if (!IsEditable)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        ApplyLicence(licence);
        return Result.Success();
    }

    /// <summary>Videos and animations are played from the video service (D-028); every other type is a PDF document.</summary>
    public static bool IsVideo(ResourceType type) => type is ResourceType.Video or ResourceType.Animation;

    /// <summary>Worksheets (exercises) may be downloaded; every other document is view-only (D-026).</summary>
    public static bool IsDownloadable(ResourceType type) => type == ResourceType.Exercise;

    /// <summary>Attaches the working version's document, replacing any earlier upload of that version.</summary>
    public Result AttachFile(ResourceFile file, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!IsEditable)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        if (IsVideo(Type))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["file"] = ["Videos and animations are uploaded as video, not as a document."] }));
        }

        Working.Attach(file, at);
        return Result.Success();
    }

    /// <summary>Starts uploading the working version's lesson video or its preview clip, replacing an earlier one of that kind.</summary>
    public Result StartVideoUpload(VideoKind kind, string videoId)
    {
        if (!IsEditable)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        if (!IsVideo(Type))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["video"] = ["Only videos and animations have video. Upload a PDF instead."] }));
        }

        if (string.IsNullOrWhiteSpace(videoId) || !Enum.IsDefined(kind))
        {
            throw new ArgumentException("A video upload needs the video service's ID and a kind.", nameof(videoId));
        }

        Working.StartVideo(kind, videoId);
        return Result.Success();
    }

    /// <summary>Records the video service's report on one of this resource's videos, whatever the version's state.</summary>
    public bool RecordVideoState(string videoId, VideoState state, int? seconds) =>
        _versions.Aggregate(false, (any, v) => v.SetVideoState(videoId, state, seconds) || any);

    // ---------------------------------------------------------------- review

    /// <summary>The online assessment this resource is published as, if it is one (Assessments module).</summary>
    public Guid? AssessmentId { get; private set; }

    /// <summary>Makes this resource the published form of an online assessment. Done once, when the assessment is created.</summary>
    public Result LinkAssessment(Guid assessmentId)
    {
        if (assessmentId == Guid.Empty)
        {
            throw new ArgumentException("An assessment ID is needed.", nameof(assessmentId));
        }

        if (AssessmentId is not null || IsVideo(Type) || PublishedVersion is not null)
        {
            return Result.Failure(ResourceErrors.WrongState("can't become an online assessment"));
        }

        AssessmentId = assessmentId;
        return Result.Success();
    }

    /// <summary>
    /// The author sends the working version for review. It must name at least one grade and subject, and have its
    /// content: a PDF, a ready video, or, for an online assessment, a frozen <paramref name="assessmentVersion"/>.
    /// </summary>
    public Result Submit(Guid by, string? changeNote, DateTimeOffset at, int? assessmentVersion = null)
    {
        if (by != AuthorUserId)
        {
            return Result.Failure(ResourceErrors.NotAuthor);
        }

        if (!IsEditable)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        var note = string.IsNullOrWhiteSpace(changeNote) ? null : changeNote.Trim();
        var errors = new Dictionary<string, string[]>();
        if (_grades.Count == 0 || _subjectCodes.Count == 0)
        {
            errors["classification"] = ["Choose at least one grade and subject before sending it for review."];
        }

        if (IsVideo(Type))
        {
            var problem = Working.VideoState switch
            {
                null => "Upload the video before sending it for review.",
                Content.VideoState.Uploading or Content.VideoState.Processing => "The video is still being processed. Send it for review when it's ready.",
                Content.VideoState.Failed => "The video couldn't be processed. Upload it again.",
                _ => null,
            };
            if (problem is not null)
            {
                errors["video"] = [problem];
            }

            if (Working.PreviewVideoState is { } clip && clip != Content.VideoState.Ready)
            {
                errors["previewVideo"] = [clip == Content.VideoState.Failed
                    ? "The preview clip couldn't be processed. Upload it again."
                    : "The preview clip is still being processed. Send it for review when it's ready."];
            }
            else if (Working.PreviewVideoSeconds > MaxPreviewClipSeconds)
            {
                errors["previewVideo"] = [$"Keep the preview clip to {MaxPreviewClipSeconds / 60} minutes."];
            }
        }
        else if (AssessmentId is not null)
        {
            if (assessmentVersion is null)
            {
                errors["assessment"] = ["Add at least one question before sending it for review."];
            }
        }
        else if (Working.File is null)
        {
            errors["file"] = ["Upload the PDF before sending it for review."];
        }

        // Exam-paper details describe papers (PDFs); an online assessment carries its own settings.
        if (IsExamPaper(Type) && ExamKind is null && AssessmentId is null)
        {
            errors["exam"] = ["Add the exam details (kind, year, duration and marks) before sending it for review."];
        }

        if (note is { Length: > ResourceVersion.MaxChangeNoteLength })
        {
            errors["changeNote"] = [$"Keep the note to {ResourceVersion.MaxChangeNoteLength} characters."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure(new ValidationError(errors));
        }

        Working.Submit(this, note, at, assessmentVersion);
        Status = ResourceStatus.Submitted;
        return Result.Success();
    }

    /// <summary>A reviewer takes the submitted version. Nobody reviews a resource they wrote or co-wrote.</summary>
    public Result StartReview(Guid reviewer, DateTimeOffset at)
    {
        if (IsWorkedOnBy(reviewer))
        {
            return Result.Failure(ResourceErrors.OwnResource);
        }

        if (Status != ResourceStatus.Submitted)
        {
            return Result.Failure(ResourceErrors.WrongState("isn't waiting for a reviewer"));
        }

        Working.StartReview(reviewer, at);
        Status = ResourceStatus.InReview;
        return Result.Success();
    }

    public Result SetChecks(Guid reviewer, IEnumerable<ContentCheck> checks)
    {
        ArgumentNullException.ThrowIfNull(checks);
        var mine = YourReview(reviewer);
        if (mine.IsFailure)
        {
            return mine;
        }

        var list = checks.ToList();
        if (list.Any(c => !Enum.IsDefined(c)))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["checks"] = ["Choose items from the checklist."] }));
        }

        Working.SetChecks(list);
        return Result.Success();
    }

    public Result RequestChanges(Guid reviewer, string? message, DateTimeOffset at)
    {
        var mine = YourReview(reviewer);
        var body = Body(message, "message", "Tell the author what to change.");
        if (mine.IsFailure || body.IsFailure)
        {
            return mine.IsFailure ? mine : Result.Failure(body.Error!);
        }

        Working.Back(VersionStatus.ChangesRequested);
        Status = ResourceStatus.ChangesRequested;
        AddComment(reviewer, CommentKind.ChangesRequested, body.Value, null, at);
        Raise(new ResourceReviewDecided(Id, Working.Number, VersionStatus.ChangesRequested, reviewer, at));
        return Result.Success();
    }

    /// <summary>Approves the version once every checklist item is confirmed. It is then published or scheduled.</summary>
    public Result Approve(Guid reviewer, string? note, DateTimeOffset at)
    {
        var mine = YourReview(reviewer);
        if (mine.IsFailure)
        {
            return mine;
        }

        if (!Enum.GetValues<ContentCheck>().All(Working.Checks.Contains))
        {
            return Result.Failure(ResourceErrors.ChecklistIncomplete);
        }

        Working.Decide(VersionStatus.Approved, reviewer, at);
        Status = ResourceStatus.Approved;
        Raise(new ResourceReviewDecided(Id, Working.Number, VersionStatus.Approved, reviewer, at));
        if (!string.IsNullOrWhiteSpace(note))
        {
            var body = Body(note, "note", string.Empty);
            if (body.IsFailure)
            {
                return Result.Failure(body.Error);
            }

            AddComment(reviewer, CommentKind.Approved, body.Value, null, at);
        }

        return Result.Success();
    }

    /// <summary>Turns the version down, with the reason. A live earlier version stays live.</summary>
    public Result Reject(Guid reviewer, string? reason, DateTimeOffset at)
    {
        var mine = YourReview(reviewer);
        var body = Body(reason, "reason", "Give the reason, so the author understands.");
        if (mine.IsFailure || body.IsFailure)
        {
            return mine.IsFailure ? mine : Result.Failure(body.Error!);
        }

        Working.Decide(VersionStatus.Rejected, reviewer, at);
        Status = PublishedVersion is null ? ResourceStatus.Rejected : ResourceStatus.Published;
        AddComment(reviewer, CommentKind.Rejected, body.Value, null, at);
        Raise(new ResourceReviewDecided(Id, Working.Number, VersionStatus.Rejected, reviewer, at));
        return Result.Success();
    }

    /// <summary>A message in the review conversation, from the author or a reviewer (the caller checks who may write).</summary>
    public Result Comment(Guid by, string? text, Guid? replyTo, DateTimeOffset at)
    {
        if (Status == ResourceStatus.Archived)
        {
            return Result.Failure(ResourceErrors.WrongState("is archived"));
        }

        if (replyTo is { } parent && _comments.All(c => c.Id != parent))
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["replyTo"] = ["Reply to a comment on this resource."] }));
        }

        var body = Body(text, "body", "Write your comment.");
        if (body.IsFailure)
        {
            return Result.Failure(body.Error);
        }

        AddComment(by, CommentKind.Comment, body.Value, replyTo, at);
        return Result.Success();
    }

    // ---------------------------------------------------------------- publishing

    public Result Publish(Guid by, DateTimeOffset at)
    {
        if (Status is not (ResourceStatus.Approved or ResourceStatus.Scheduled))
        {
            return Result.Failure(ResourceErrors.WrongState("hasn't been approved"));
        }

        if (PublishedVersion is { } live)
        {
            _versions.Single(v => v.Number == live).Supersede();
        }

        Working.Publish(by, at);
        PublishedVersion = Working.Number;
        Status = ResourceStatus.Published;
        Raise(new ResourcePublished(Id, Working.Number, by, at));
        return Result.Success();
    }

    public Result Schedule(Guid by, DateTimeOffset when, DateTimeOffset now)
    {
        if (Status is not (ResourceStatus.Approved or ResourceStatus.Scheduled))
        {
            return Result.Failure(ResourceErrors.WrongState("hasn't been approved"));
        }

        if (when <= now)
        {
            return Result.Failure(new ValidationError(new Dictionary<string, string[]> { ["publishAt"] = ["Choose a time in the future, or publish now."] }));
        }

        Working.Schedule(by, when);
        Status = ResourceStatus.Scheduled;
        return Result.Success();
    }

    public Result Unschedule()
    {
        if (Status != ResourceStatus.Scheduled)
        {
            return Result.Failure(ResourceErrors.WrongState("isn't scheduled"));
        }

        Working.Unschedule();
        Status = ResourceStatus.Approved;
        return Result.Success();
    }

    /// <summary>Publishes a scheduled version whose time has come, as the person who scheduled it.</summary>
    public bool PublishIfDue(DateTimeOffset now) =>
        Status == ResourceStatus.Scheduled && Working.ScheduledFor <= now && Publish(Working.ScheduledBy!.Value, now).IsSuccess;

    /// <summary>
    /// Starts the next version of a published resource from its current copy. The published version stays live
    /// until the new one is approved and published.
    /// </summary>
    public Result StartNewVersion(Guid by, DateTimeOffset at)
    {
        if (Status != ResourceStatus.Published)
        {
            return Result.Failure(ResourceErrors.WrongState("isn't published, so its current version can still be changed"));
        }

        var previous = Working;
        var next = ResourceVersion.Start(Id, previous.Number + 1, by, at);
        if (previous.File is { } file)
        {
            // Starts from the live document and videos; a new upload replaces them for this version only.
            next.Attach(file, at);
        }

        next.CopyVideosFrom(previous);

        _versions.Add(next);
        Status = ResourceStatus.Draft;
        return Result.Success();
    }

    /// <summary>Withdraws the resource, including from learners if it was live. Kept, never deleted.</summary>
    public Result Archive(DateTimeOffset at)
    {
        if (Status == ResourceStatus.Archived)
        {
            return Result.Failure(ResourceErrors.NotEditable);
        }

        Status = ResourceStatus.Archived;
        ArchivedAt = at;
        return Result.Success();
    }

    /// <summary>Hides a resource that was published, from everyone at once, until staff restore it or withdraw it for good.</summary>
    public Result TakeDown(string reason, Guid by, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(reason);
        if (PublishedVersion is null)
        {
            return Result.Failure(ResourceErrors.WrongState("was never published"));
        }

        if (TakenDownAt is not null)
        {
            return Result.Failure(ResourceErrors.WrongState("has already been taken down"));
        }

        (TakenDownAt, TakenDownBy, TakedownReason, TakenDownFrom) = (at, by, reason.Trim(), Status);
        Status = ResourceStatus.Archived;
        ArchivedAt ??= at;
        Raise(new ResourceTakedownChanged(Id, TakedownStage.TakenDown, at));
        return Result.Success();
    }

    /// <summary>Puts it back as it was before it was taken down.</summary>
    public Result Restore(DateTimeOffset at)
    {
        if (TakenDownFrom is not { } from || TakedownIsFinal)
        {
            return Result.Failure(ResourceErrors.WrongState("isn't waiting for a decision"));
        }

        Status = from;
        if (from != ResourceStatus.Archived)
        {
            ArchivedAt = null;
        }

        (TakenDownAt, TakenDownBy, TakedownReason, TakenDownFrom) = (null, null, null, null);
        Raise(new ResourceTakedownChanged(Id, TakedownStage.Restored, at));
        return Result.Success();
    }

    /// <summary>It stays hidden for good.</summary>
    public Result WithdrawForGood(DateTimeOffset at)
    {
        if (TakenDownAt is null || TakedownIsFinal)
        {
            return Result.Failure(ResourceErrors.WrongState("isn't waiting for a decision"));
        }

        TakedownIsFinal = true;
        Raise(new ResourceTakedownChanged(Id, TakedownStage.Withdrawn, at));
        return Result.Success();
    }

    /// <summary>Tags are compared in lower case with single spaces, so "Past Papers" and "past  papers" are one tag.</summary>
    public static string NormalizeTag(string? tag) => string.Join(' ', (tag ?? string.Empty).Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private Result YourReview(Guid reviewer)
    {
        if (Status != ResourceStatus.InReview)
        {
            return Result.Failure(ResourceErrors.WrongState("isn't in review"));
        }

        return Working.ReviewerUserId == reviewer ? Result.Success() : Result.Failure(ResourceErrors.NotYourReview);
    }

    private static Result<string> Body(string? text, string field, string missing)
    {
        var t = text?.Trim() ?? string.Empty;
        if (t.Length == 0 || t.Length > ResourceComment.MaxBodyLength)
        {
            return Result.Failure<string>(new ValidationError(new Dictionary<string, string[]>
            {
                [field] = [t.Length == 0 ? missing : $"Keep it to {ResourceComment.MaxBodyLength} characters."],
            }));
        }

        return t;
    }

    private void AddComment(Guid by, CommentKind kind, string body, Guid? replyTo, DateTimeOffset at) =>
        _comments.Add(ResourceComment.Create(Id, Working.Number, by, kind, body, replyTo, at));

    private void ApplyLicence(ResourceLicence licence)
    {
        LicenceType = licence.Type;
        RightsHolder = licence.RightsHolder;
        LicenceReference = licence.Reference;
        LicenceExpiresOn = licence.ExpiresOn;
    }

    private static void Replace<T>(List<T> list, IEnumerable<T> items)
    {
        list.Clear();
        list.AddRange(items);
    }

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N} \-]*$")]
    private static partial Regex TagFormat();
}

public static class ResourceErrors
{
    public static readonly Error NotEditable = Error.Conflict("content.not_editable", "Only a draft, or a version sent back for changes, can be changed.");

    public static readonly Error NotAuthor = Error.Conflict("content.not_author", "Only the resource's lead author can send it for review.");

    public static readonly Error NotLead = Error.Conflict("content.not_lead", "Only the resource's lead author can do that.");

    public static readonly Error OwnResource = Error.Conflict("content.own_resource", "You can't review your own resource. Another reviewer must take it.");

    public static readonly Error NotYourReview = Error.Conflict("content.not_your_review", "Another reviewer is reviewing this resource.");

    public static readonly Error ChecklistIncomplete = Error.Conflict("content.checklist_incomplete", "Confirm every item on the checklist before approving.");

    public static Error WrongState(string why) => Error.Conflict("content.wrong_state", $"This resource {why}.");
}
