using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Compliance;
using Phronesis.Application.Academic;
using Phronesis.Domain.Compliance;
using Phronesis.Domain.Common;
using Phronesis.Domain.People;

namespace Phronesis.Application.People;

public interface ITeacherRepository
{
    Task<TeacherProfile?> FindProfileByUserAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>The person's most recent application, whatever its status.</summary>
    Task<TeacherApplication?> FindLatestApplicationAsync(Guid teacherUserId, CancellationToken cancellationToken);

    Task<TeacherApplication?> FindApplicationAsync(Guid applicationId, CancellationToken cancellationToken);

    Task<IReadOnlyList<TeacherDocument>> ListDocumentsAsync(Guid applicationId, CancellationToken cancellationToken);

    Task<TeacherDocument?> FindDocumentAsync(Guid documentId, CancellationToken cancellationToken);

    void Add(TeacherProfile profile);

    void Add(TeacherApplication application);

    void Add(TeacherDocument document);

    void Remove(TeacherDocument document);
}

public static class TeacherErrors
{
    public static readonly Error NotATeacher =
        Error.Forbidden("people.not_a_teacher", "Only teacher accounts can apply to teach.");

    public static readonly Error DetailsFirst = Error.Conflict(
        "people.teacher_details_first", "Fill in your details first, then choose what you can teach.");

    public static readonly Error DocumentNotFound =
        Error.NotFound("people.document_not_found", "This document isn't on your application.");

    public static readonly Error TooManyDocuments = Error.Conflict(
        "people.too_many_documents",
        $"An application can carry up to {TeacherDocument.MaxPerApplication} documents. Remove one you no longer need first.");

    public static readonly Error Blocked = Error.Forbidden(
        "people.teacher_blocked", "Your teaching account is suspended or revoked, so it can't be changed. Contact Phronesis support.");

    public static readonly Error Incomplete = Error.Conflict(
        "people.application_incomplete", "Some parts of your application are still missing. Complete each step, then submit.");
}

// ---------------------------------------------------------------- responses

public sealed record TeacherDetailsResponse(
    DateOnly DateOfBirth,
    int CountyCode,
    string PhoneNumber,
    string Bio,
    int YearsOfExperience,
    string? TscNumber,
    IReadOnlyList<TeacherQualification> Qualifications);

/// <param name="ReviewNote">The reviewer's reason when a document isn't accepted.</param>
public sealed record TeacherDocumentItem(
    Guid Id,
    TeacherDocumentType Type,
    string FileName,
    string ContentType,
    long SizeBytes,
    DateTimeOffset UploadedAt,
    TeacherDocumentStatus Status,
    string? ReviewNote);

/// <param name="Provided">At least one document of this type that hasn't been turned down.</param>
public sealed record RequiredDocument(TeacherDocumentType Type, bool Provided);

/// <summary>What an approved teacher still has to do before teaching.</summary>
/// <param name="AgreementVersion">The current teacher agreement, or null while Phronesis hasn't published one.</param>
/// <param name="FeePaid">Finance confirmed the onboarding fee.</param>
/// <param name="Fee">The fee's amount and any open invoice for it; null once paid.</param>
public sealed record TeacherOnboardingResponse(
    int? AgreementVersion,
    string? AgreementTitle,
    bool AgreementAccepted,
    DateTimeOffset? AgreementAcceptedAt,
    bool FeePaid,
    Commerce.OnboardingFeeStatus? Fee);

/// <param name="ByYou">You made this move (started or submitted); otherwise a reviewer did.</param>
/// <param name="Note">The reviewer's reason, for changes requested and decisions.</param>
public sealed record ApplicationHistoryItem(ApplicationStatus Status, DateTimeOffset At, bool ByYou, string? Note);

/// <summary>Your application to teach, as far as it has got.</summary>
/// <param name="Started">False until the first save; the rest is then empty.</param>
/// <param name="IsEditable">You may change your details: it's a draft or changes were requested.</param>
/// <param name="CanSubmit">Editable, and every step and required document is there.</param>
public sealed record TeacherApplicationResponse(
    bool Started,
    ApplicationStatus Status,
    bool IsEditable,
    bool CanSubmit,
    DateTimeOffset? SubmittedAt,
    TeacherStatus TeacherStatus,
    TeacherDetailsResponse? Details,
    IReadOnlyList<TeacherCompetence> Competences,
    IReadOnlyList<TeacherDocumentItem> Documents,
    IReadOnlyList<RequiredDocument> RequiredDocuments,
    IReadOnlyList<ApplicationHistoryItem> History,
    InterviewResponse? Interview,
    TeacherOnboardingResponse? Onboarding = null,
    string? StandingReason = null);

internal static class TeacherApplications
{
    public static readonly TeacherApplicationResponse NotStarted =
        new(false, ApplicationStatus.Draft, true, false, null, TeacherStatus.Applicant, null, [], [], [], [], null);

    public static IReadOnlyList<RequiredDocument> Requirements(TeacherProfile profile, IReadOnlyList<TeacherDocument> documents) =>
        TeacherDocumentRequirements.For(profile)
            .Select(type => new RequiredDocument(type, documents.Any(d => d.Type == type && d.CountsTowardsRequirements)))
            .ToList();

    public static bool IsComplete(TeacherProfile profile, IReadOnlyList<TeacherDocument> documents) =>
        profile.HasDetails && profile.HasCompetences && Requirements(profile, documents).All(r => r.Provided);

    public static async Task<TeacherApplicationResponse> ResponseAsync(
        ITeacherRepository teachers, TeacherProfile profile, TeacherApplication application, CancellationToken cancellationToken) =>
        ToResponse(profile, application, await teachers.ListDocumentsAsync(application.Id, cancellationToken));

    public static TeacherApplicationResponse ToResponse(TeacherProfile profile, TeacherApplication application, IReadOnlyList<TeacherDocument> documents) =>
        new(
            true,
            application.Status,
            application.IsEditable,
            application.IsEditable && IsComplete(profile, documents),
            application.SubmittedAt,
            profile.Status,
            profile.HasDetails
                ? new TeacherDetailsResponse(
                    profile.DateOfBirth, profile.CountyCode, profile.PhoneNumber, profile.Bio, profile.YearsOfExperience, profile.TscNumber, profile.Qualifications)
                : null,
            profile.Competences,
            documents
                .OrderBy(d => d.Type).ThenBy(d => d.UploadedAt)
                .Select(d => new TeacherDocumentItem(d.Id, d.Type, d.OriginalName, d.ContentType, d.SizeBytes, d.UploadedAt, d.Status, d.ReviewNote))
                .ToList(),
            Requirements(profile, documents),
            application.History
                .OrderBy(h => h.At)
                .Select(h => new ApplicationHistoryItem(h.Status, h.At, h.ActorUserId == application.TeacherUserId, h.Note))
                .ToList(),
            application is { Status: ApplicationStatus.InterviewScheduled, InterviewAt: { } at, MeetLink: { } link } ? new InterviewResponse(at, link) : null,
            null,
            profile.IsBlocked ? profile.StandingReason : null);

    /// <summary>Onboarding, once the application is approved (and while the teacher is active or suspended).</summary>
    public static async Task<TeacherOnboardingResponse?> OnboardingAsync(
        TeacherProfile profile, AgreementStatus agreements, Commerce.OnboardingFees fees, CancellationToken cancellationToken)
    {
        if (profile.Status is TeacherStatus.Applicant or TeacherStatus.Revoked)
        {
            return null;
        }

        var agreement = await agreements.CurrentAsync(LegalDocumentKind.TeacherAgreement, cancellationToken);
        return new TeacherOnboardingResponse(
            agreement?.Version, agreement?.Title, profile.AgreementAcceptedAt is not null, profile.AgreementAcceptedAt, profile.OnboardingFeePaidAt is not null,
            profile.OnboardingFeePaidAt is null ? await fees.ForAsync(profile.UserId, cancellationToken) : null);
    }

    /// <summary>The applicant's profile and open application, created on first use.</summary>
    public static async Task<Result<(TeacherProfile Profile, TeacherApplication Application)>> EditableAsync(
        ICurrentUser current, ITeacherRepository teachers, IClock clock, CancellationToken cancellationToken)
    {
        if (!current.Roles.Contains(Authorization.Roles.Teacher.Key))
        {
            return TeacherErrors.NotATeacher;
        }

        var userId = current.RequiredUserId;
        var profile = await teachers.FindProfileByUserAsync(userId, cancellationToken);
        if (profile is null)
        {
            profile = TeacherProfile.Start(userId);
            teachers.Add(profile);
        }

        var application = await teachers.FindLatestApplicationAsync(userId, cancellationToken);
        if (application is null)
        {
            application = TeacherApplication.Start(userId, clock.UtcNow);
            teachers.Add(application);
        }

        if (profile.IsBlocked)
        {
            return TeacherErrors.Blocked;
        }

        return application.IsEditable ? (profile, application) : ApplicationErrors.NotEditable;
    }
}

// ---------------------------------------------------------------- queries

public sealed record GetMyTeacherApplication : IQuery<TeacherApplicationResponse>;

internal sealed class GetMyTeacherApplicationHandler(
    ICurrentUser current, ITeacherRepository teachers, AgreementStatus agreements, Commerce.OnboardingFees fees)
    : IQueryHandler<GetMyTeacherApplication, TeacherApplicationResponse>
{
    public async Task<Result<TeacherApplicationResponse>> Handle(GetMyTeacherApplication query, CancellationToken cancellationToken)
    {
        if (!current.Roles.Contains(Authorization.Roles.Teacher.Key))
        {
            return TeacherErrors.NotATeacher;
        }

        var profile = await teachers.FindProfileByUserAsync(current.RequiredUserId, cancellationToken);
        var application = await teachers.FindLatestApplicationAsync(current.RequiredUserId, cancellationToken);
        if (profile is null || application is null)
        {
            return TeacherApplications.NotStarted;
        }

        var response = await TeacherApplications.ResponseAsync(teachers, profile, application, cancellationToken);
        return response with { Onboarding = await TeacherApplications.OnboardingAsync(profile, agreements, fees, cancellationToken) };
    }
}

// ---------------------------------------------------------------- step 1: details

public sealed record SaveMyTeacherDetails(
    DateOnly DateOfBirth,
    int CountyCode,
    string PhoneNumber,
    string Bio,
    int YearsOfExperience,
    string? TscNumber,
    IReadOnlyList<TeacherQualification> Qualifications) : ICommand<TeacherApplicationResponse>;

internal sealed class SaveMyTeacherDetailsValidator : AbstractValidator<SaveMyTeacherDetails>
{
    public const int MinBioLength = 50;

    public SaveMyTeacherDetailsValidator()
    {
        RuleFor(c => c.CountyCode).Must(c => Counties.Find(c) is not null).WithMessage("Choose your county.");
        RuleFor(c => c.Bio).Cascade(CascadeMode.Stop)
            .Must(b => (b?.Trim().Length ?? 0) >= MinBioLength)
            .WithMessage($"Write at least {MinBioLength} characters about your teaching: what you teach, where and how.")
            .Must(b => b.Trim().Length <= TeacherProfile.MaxBioLength)
            .WithMessage($"Keep it to {TeacherProfile.MaxBioLength} characters.");
        RuleFor(c => c.YearsOfExperience).InclusiveBetween(0, 60).WithMessage("Enter your years of teaching experience, from 0 to 60.");
        RuleFor(c => c.Qualifications).Cascade(CascadeMode.Stop).NotNull().WithMessage("Add at least one qualification.").Must(q => q.Count <= TeacherProfile.MaxQualifications)
            .WithMessage($"List up to {TeacherProfile.MaxQualifications} qualifications: your highest and most relevant.");
        RuleForEach(c => c.Qualifications).ChildRules(q =>
        {
            q.RuleFor(x => x.Title).Must(t => !string.IsNullOrWhiteSpace(t)).WithMessage("Enter the qualification, e.g. BEd (Science).")
                .MaximumLength(TeacherProfile.MaxTextLength).WithMessage($"Keep it to {TeacherProfile.MaxTextLength} characters.");
            q.RuleFor(x => x.Institution).Must(t => !string.IsNullOrWhiteSpace(t)).WithMessage("Enter where you studied.")
                .MaximumLength(TeacherProfile.MaxTextLength).WithMessage($"Keep it to {TeacherProfile.MaxTextLength} characters.");
        });
    }
}

internal sealed class SaveMyTeacherDetailsHandler(ICurrentUser current, ITeacherRepository teachers, IClock clock)
    : ICommandHandler<SaveMyTeacherDetails, TeacherApplicationResponse>
{
    public async Task<Result<TeacherApplicationResponse>> Handle(SaveMyTeacherDetails command, CancellationToken cancellationToken)
    {
        var editable = await TeacherApplications.EditableAsync(current, teachers, clock, cancellationToken);
        if (editable.IsFailure)
        {
            return editable.Error;
        }

        var (profile, application) = editable.Value;
        var updated = profile.UpdateDetails(
            command.DateOfBirth, command.CountyCode, command.PhoneNumber, command.Bio, command.YearsOfExperience, command.TscNumber,
            command.Qualifications, KenyaTime.Today(clock.UtcNow));
        return updated.IsFailure ? updated.Error : await TeacherApplications.ResponseAsync(teachers, profile, application, cancellationToken);
    }
}

// ---------------------------------------------------------------- step 2: competences

public sealed record SaveMyTeacherCompetences(IReadOnlyList<TeacherCompetence> Competences) : ICommand<TeacherApplicationResponse>;

internal sealed class SaveMyTeacherCompetencesValidator : AbstractValidator<SaveMyTeacherCompetences>
{
    public SaveMyTeacherCompetencesValidator(ICurriculumCatalogue catalogue) =>
        RuleFor(c => c.Competences).Cascade(CascadeMode.Stop)
            .NotEmpty().WithMessage("Choose at least one subject you can teach, and the grades.")
            .Must(list => list.Count <= TeacherProfile.MaxCompetences)
            .WithMessage($"Choose up to {TeacherProfile.MaxCompetences} grade and subject pairs: the ones you teach best.")
            .MustAsync(async (list, ct) =>
            {
                var curriculum = await catalogue.CurrentAsync(ct);
                return list.All(c => curriculum.IsOffered(c.Grade, c.SubjectCode));
            })
            .WithMessage("Choose subjects offered in each grade.");
}

internal sealed class SaveMyTeacherCompetencesHandler(ICurrentUser current, ITeacherRepository teachers, IClock clock)
    : ICommandHandler<SaveMyTeacherCompetences, TeacherApplicationResponse>
{
    public async Task<Result<TeacherApplicationResponse>> Handle(SaveMyTeacherCompetences command, CancellationToken cancellationToken)
    {
        var editable = await TeacherApplications.EditableAsync(current, teachers, clock, cancellationToken);
        if (editable.IsFailure)
        {
            return editable.Error;
        }

        var (profile, application) = editable.Value;
        if (!profile.HasDetails)
        {
            return TeacherErrors.DetailsFirst;
        }

        profile.SetCompetences(command.Competences);
        return await TeacherApplications.ResponseAsync(teachers, profile, application, cancellationToken);
    }
}

// ---------------------------------------------------------------- step 3: documents

/// <summary>A document file as uploaded. The stream is read once, by storage, which checks its size and contents.</summary>
public sealed record UploadMyTeacherDocument(TeacherDocumentType Type, Stream Content, string FileName) : ICommand<TeacherApplicationResponse>;

internal sealed class UploadMyTeacherDocumentValidator : AbstractValidator<UploadMyTeacherDocument>
{
    public UploadMyTeacherDocumentValidator()
    {
        RuleFor(c => c.Type).IsInEnum().WithMessage("Choose what kind of document this is.");
        RuleFor(c => c.FileName).NotEmpty().WithMessage("Choose a file to upload.");
    }
}

internal sealed class UploadMyTeacherDocumentHandler(ICurrentUser current, ITeacherRepository teachers, IFileStorage storage, IClock clock)
    : ICommandHandler<UploadMyTeacherDocument, TeacherApplicationResponse>
{
    public async Task<Result<TeacherApplicationResponse>> Handle(UploadMyTeacherDocument command, CancellationToken cancellationToken)
    {
        var editable = await TeacherApplications.EditableAsync(current, teachers, clock, cancellationToken);
        if (editable.IsFailure)
        {
            return editable.Error;
        }

        var (profile, application) = editable.Value;
        if (!profile.HasDetails)
        {
            return TeacherErrors.DetailsFirst;
        }

        var existing = await teachers.ListDocumentsAsync(application.Id, cancellationToken);
        if (existing.Count >= TeacherDocument.MaxPerApplication)
        {
            return TeacherErrors.TooManyDocuments;
        }

        var stored = await storage.SaveAsync(command.Content, command.FileName, UploadPolicy.VerificationDocument, cancellationToken);
        if (stored.IsFailure)
        {
            return Result.Failure<TeacherApplicationResponse>(new ValidationError(new Dictionary<string, string[]>
            {
                ["file"] = [stored.Error.Message],
            }));
        }

        var file = stored.Value;
        var document = TeacherDocument.Upload(
            application.Id, current.RequiredUserId, command.Type, file.Key, file.ContentType, file.SizeBytes, file.Sha256, file.OriginalName, clock.UtcNow);
        teachers.Add(document);
        return TeacherApplications.ToResponse(profile, application, [.. existing, document]);
    }
}

public sealed record RemoveMyTeacherDocument(Guid DocumentId) : ICommand<TeacherApplicationResponse>;

internal sealed class RemoveMyTeacherDocumentHandler(ICurrentUser current, ITeacherRepository teachers, IClock clock)
    : ICommandHandler<RemoveMyTeacherDocument, TeacherApplicationResponse>
{
    public async Task<Result<TeacherApplicationResponse>> Handle(RemoveMyTeacherDocument command, CancellationToken cancellationToken)
    {
        var editable = await TeacherApplications.EditableAsync(current, teachers, clock, cancellationToken);
        if (editable.IsFailure)
        {
            return editable.Error;
        }

        var (profile, application) = editable.Value;
        var document = await teachers.FindDocumentAsync(command.DocumentId, cancellationToken);
        if (document is null || document.ApplicationId != application.Id)
        {
            return TeacherErrors.DocumentNotFound;
        }

        var removed = document.Remove(clock.UtcNow);
        if (removed.IsFailure)
        {
            return removed.Error;
        }

        teachers.Remove(document);
        var remaining = (await teachers.ListDocumentsAsync(application.Id, cancellationToken)).Where(d => d.Id != document.Id).ToList();
        return TeacherApplications.ToResponse(profile, application, remaining);
    }
}

/// <summary>After the removal is saved, the file goes too.</summary>
internal sealed class DeleteRemovedDocumentFile(IFileStorage storage) : IDomainEventHandler<TeacherDocumentRemoved>
{
    public Task Handle(TeacherDocumentRemoved domainEvent, CancellationToken cancellationToken) =>
        storage.DeleteAsync(domainEvent.StorageKey, cancellationToken);
}

// ---------------------------------------------------------------- step 4: submit

/// <param name="Declaration">The applicant confirms the information and documents are true and their own.</param>
[Audited("teacher.application_submit")]
public sealed record SubmitMyTeacherApplication(bool Declaration) : ICommand<TeacherApplicationResponse>;

internal sealed class SubmitMyTeacherApplicationValidator : AbstractValidator<SubmitMyTeacherApplication>
{
    public SubmitMyTeacherApplicationValidator() =>
        RuleFor(c => c.Declaration).Equal(true).WithMessage("Confirm that your information and documents are true and your own.");
}

internal sealed class SubmitMyTeacherApplicationHandler(ICurrentUser current, ITeacherRepository teachers, IAuditTrail audit, IClock clock)
    : ICommandHandler<SubmitMyTeacherApplication, TeacherApplicationResponse>
{
    public async Task<Result<TeacherApplicationResponse>> Handle(SubmitMyTeacherApplication command, CancellationToken cancellationToken)
    {
        var editable = await TeacherApplications.EditableAsync(current, teachers, clock, cancellationToken);
        if (editable.IsFailure)
        {
            return editable.Error;
        }

        var (profile, application) = editable.Value;
        var documents = await teachers.ListDocumentsAsync(application.Id, cancellationToken);
        if (!TeacherApplications.IsComplete(profile, documents))
        {
            return TeacherErrors.Incomplete;
        }

        var submitted = application.Submit(clock.UtcNow);
        if (submitted.IsFailure)
        {
            return submitted.Error;
        }

        audit.Record("teacher.application_submit", nameof(TeacherApplication), application.Id.ToString(), after: new { application.Submissions });
        return TeacherApplications.ToResponse(profile, application, documents);
    }
}

// ---------------------------------------------------------------- reviewer access to a document

/// <summary>Where a document's file is, for streaming to a reviewer.</summary>
public sealed record DocumentFile(string StorageKey, string ContentType, string FileName);

/// <summary>
/// A reviewer opens an applicant's document. Only submitted applications' documents can be opened, and
/// every opening is written to the audit log (a command, so the log entry is saved with it).
/// </summary>
public sealed record OpenTeacherDocument(Guid ApplicationId, Guid DocumentId) : ICommand<DocumentFile>;

internal sealed class OpenTeacherDocumentHandler(ITeacherRepository teachers, IAuditTrail audit) : ICommandHandler<OpenTeacherDocument, DocumentFile>
{
    public async Task<Result<DocumentFile>> Handle(OpenTeacherDocument command, CancellationToken cancellationToken)
    {
        var document = await teachers.FindDocumentAsync(command.DocumentId, cancellationToken);
        var application = document is null ? null : await teachers.FindApplicationAsync(document.ApplicationId, cancellationToken);

        // Drafts stay private to the applicant: reviewers see documents only once the application has been sent.
        if (document is null || application is null || document.ApplicationId != command.ApplicationId || application.Submissions == 0)
        {
            return Error.NotFound("people.document_not_found", "There is no such document on a submitted application.");
        }

        audit.Record("teacher.document_view", nameof(TeacherDocument), document.Id.ToString(), after: new { document.Type, ApplicationId = application.Id });
        return new DocumentFile(document.StorageKey, document.ContentType, document.OriginalName);
    }
}

// ---------------------------------------------------------------- onboarding: the teacher agreement

/// <param name="Version">The version the teacher read; it must still be the current one.</param>
[Audited("teacher.agreement_accept")]
public sealed record AcceptTeacherAgreement(int Version) : ICommand<TeacherApplicationResponse>;

internal sealed class AcceptTeacherAgreementHandler(
    ICurrentUser current, ITeacherRepository teachers, AgreementStatus agreements, Commerce.OnboardingFees fees, IRequestContext request, IAuditTrail audit,
    IClock clock)
    : ICommandHandler<AcceptTeacherAgreement, TeacherApplicationResponse>
{
    public async Task<Result<TeacherApplicationResponse>> Handle(AcceptTeacherAgreement command, CancellationToken cancellationToken)
    {
        if (!current.Roles.Contains(Authorization.Roles.Teacher.Key))
        {
            return TeacherErrors.NotATeacher;
        }

        var profile = await teachers.FindProfileByUserAsync(current.RequiredUserId, cancellationToken);
        var application = await teachers.FindLatestApplicationAsync(current.RequiredUserId, cancellationToken);
        if (profile is null || application is null)
        {
            return TeacherStandingErrors.NotAwaitingAgreement;
        }

        var now = clock.UtcNow;
        var accepted = profile.AcceptAgreement(command.Version, now);
        if (accepted.IsFailure)
        {
            return accepted.Error;
        }

        if (await agreements.AcceptOneAsync(current.RequiredUserId, LegalDocumentKind.TeacherAgreement, command.Version, now, request.IpAddress, request.UserAgent, cancellationToken) is { } error)
        {
            return error;
        }

        audit.Record("teacher.agreement_accept", "Teacher", profile.UserId.ToString(), after: new { command.Version });
        var response = await TeacherApplications.ResponseAsync(teachers, profile, application, cancellationToken);
        return response with { Onboarding = await TeacherApplications.OnboardingAsync(profile, agreements, fees, cancellationToken) };
    }
}
