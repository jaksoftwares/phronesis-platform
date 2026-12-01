using Phronesis.Domain.Common;

namespace Phronesis.Domain.People;

public enum TeacherDocumentType
{
    /// <summary>National ID card or passport.</summary>
    NationalId,

    /// <summary>An academic or professional certificate (one per qualification).</summary>
    Certificate,

    /// <summary>Teachers Service Commission registration certificate.</summary>
    TscCertificate,

    /// <summary>Certificate of good conduct (police clearance), for safeguarding.</summary>
    GoodConduct,

    Other,
}

public enum TeacherDocumentStatus
{
    /// <summary>Uploaded; not yet checked by a reviewer.</summary>
    Pending,

    Accepted,

    /// <summary>Not accepted (unreadable, expired, wrong person…); the reviewer says why.</summary>
    Rejected,
}

public static class TeacherDocumentErrors
{
    public static readonly Error Locked = Error.Conflict(
        "people.document_locked", "This document has been accepted by our reviewer, so it stays with your application.");

    public static readonly Error AlreadyReviewed = Error.Conflict(
        "people.document_already_reviewed", "This document has already been checked.");

    public static readonly ValidationError ReasonRequired = new(new Dictionary<string, string[]>
    {
        ["note"] = ["Say why the document isn't accepted, so the applicant can replace it."],
    });
}

/// <summary>
/// A verification document uploaded with an application to teach (P3.6). The file lives in private storage
/// under <see cref="StorageKey"/>; only the applicant's own metadata and reviewers' logged views reach it.
/// </summary>
public sealed class TeacherDocument : AggregateRoot
{
    public const int MaxPerApplication = 20;
    public const int MaxNoteLength = 500;

    private TeacherDocument()
    {
    }

    private TeacherDocument(Guid applicationId, Guid teacherUserId, TeacherDocumentType type)
    {
        ApplicationId = applicationId;
        TeacherUserId = teacherUserId;
        Type = type;
        Status = TeacherDocumentStatus.Pending;
    }

    public Guid ApplicationId { get; private set; }

    public Guid TeacherUserId { get; private set; }

    public TeacherDocumentType Type { get; private set; }

    public string StorageKey { get; private set; } = string.Empty;

    public string ContentType { get; private set; } = string.Empty;

    public long SizeBytes { get; private set; }

    /// <summary>SHA-256 of the file, so a later copy can be checked against what was reviewed.</summary>
    public string Sha256 { get; private set; } = string.Empty;

    /// <summary>The applicant's file name, kept for display only.</summary>
    public string OriginalName { get; private set; } = string.Empty;

    public DateTimeOffset UploadedAt { get; private set; }

    public TeacherDocumentStatus Status { get; private set; }

    public string? ReviewNote { get; private set; }

    public Guid? ReviewedBy { get; private set; }

    public DateTimeOffset? ReviewedAt { get; private set; }

    public bool CountsTowardsRequirements => Status != TeacherDocumentStatus.Rejected;

    public static TeacherDocument Upload(
        Guid applicationId, Guid teacherUserId, TeacherDocumentType type, string storageKey, string contentType, long sizeBytes, string sha256,
        string originalName, DateTimeOffset at)
    {
        if (applicationId == Guid.Empty || teacherUserId == Guid.Empty)
        {
            throw new ArgumentException("A document belongs to an application.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(storageKey);
        return new TeacherDocument(applicationId, teacherUserId, type)
        {
            StorageKey = storageKey,
            ContentType = contentType,
            SizeBytes = sizeBytes,
            Sha256 = sha256,
            OriginalName = originalName,
            UploadedAt = at,
        };
    }

    /// <summary>A reviewer's verdict. Not accepting needs a reason the applicant will see.</summary>
    public Result Review(Guid reviewerId, bool accepted, string? note, DateTimeOffset at)
    {
        if (Status != TeacherDocumentStatus.Pending)
        {
            return Result.Failure(TeacherDocumentErrors.AlreadyReviewed);
        }

        var trimmed = string.IsNullOrWhiteSpace(note) ? null : note.Trim()[..Math.Min(note.Trim().Length, MaxNoteLength)];
        if (!accepted && trimmed is null)
        {
            return Result.Failure(TeacherDocumentErrors.ReasonRequired);
        }

        Status = accepted ? TeacherDocumentStatus.Accepted : TeacherDocumentStatus.Rejected;
        ReviewNote = trimmed;
        ReviewedBy = reviewerId;
        ReviewedAt = at;
        return Result.Success();
    }

    /// <summary>The applicant takes it off their application; the file is deleted once that is saved.</summary>
    public Result Remove(DateTimeOffset at)
    {
        if (Status == TeacherDocumentStatus.Accepted)
        {
            return Result.Failure(TeacherDocumentErrors.Locked);
        }

        Raise(new TeacherDocumentRemoved(Id, StorageKey, at));
        return Result.Success();
    }
}

public sealed record TeacherDocumentRemoved(Guid DocumentId, string StorageKey, DateTimeOffset At) : DomainEvent(At);

/// <summary>Which documents an application must carry before it can be submitted.</summary>
public static class TeacherDocumentRequirements
{
    /// <summary>ID, a certificate and good conduct always; the TSC certificate when a TSC number is given.</summary>
    public static IReadOnlyList<TeacherDocumentType> For(TeacherProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return profile.TscNumber is null
            ? [TeacherDocumentType.NationalId, TeacherDocumentType.Certificate, TeacherDocumentType.GoodConduct]
            : [TeacherDocumentType.NationalId, TeacherDocumentType.Certificate, TeacherDocumentType.TscCertificate, TeacherDocumentType.GoodConduct];
    }
}
