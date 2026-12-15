using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;
using Phronesis.Domain.People;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Application.People;

/// <summary>Which part of the review queue to show: where applications are in the review.</summary>
public enum ReviewStage
{
    /// <summary>Submitted (or resubmitted) and waiting for a reviewer.</summary>
    Waiting,

    /// <summary>Under review or interview scheduled.</summary>
    InReview,

    /// <summary>Sent back to the applicant.</summary>
    ChangesRequested,

    /// <summary>Approved or rejected.</summary>
    Decided,
}

public sealed record PersonName(string Name, string Email);

public sealed record TeacherApplicationListItem(
    Guid Id,
    string ApplicantName,
    string ApplicantEmail,
    int CountyCode,
    ApplicationStatus Status,
    DateTimeOffset? SubmittedAt,
    int Submissions,
    string? ReviewerName,
    bool AssignedToYou);

/// <summary>Read side of the review queue, joining applications with names (Infrastructure).</summary>
public interface ITeacherReviewDirectory
{
    Task<PagedResult<TeacherApplicationListItem>> ListAsync(
        ReviewStage stage, Guid viewerId, bool onlyMine, PageRequest page, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<Guid, PersonName>> NamesAsync(IEnumerable<Guid> userIds, CancellationToken cancellationToken);
}

/// <summary>Emails to the applicant as their application moves on (Razor templates in Infrastructure).</summary>
public interface ITeacherEmails
{
    /// <param name="note">The reviewer's words (changes needed, reason for a decision), quoted in the email.</param>
    /// <param name="interviewAt">With <paramref name="meetLink"/>: the interview to join.</param>
    Task SendApplicationUpdateAsync(
        EmailRecipient to, string subject, string message, string? note, DateTimeOffset? interviewAt, string? meetLink, CancellationToken cancellationToken);
}

public static class ReviewErrors
{
    public static readonly Error NotFound =
        Error.NotFound("people.application_not_found", "There is no such application.");

    public static Error ApprovalBlocked(IEnumerable<string> blockers) => Error.Conflict(
        "people.approval_blocked", "Before approving: " + string.Join(" ", blockers));

    public static readonly Error NotInReview = Error.Conflict(
        "people.application_not_in_review", "Documents and the checklist can only be changed while the application is in review.");
}

// ---------------------------------------------------------------- queue

public sealed record ListTeacherApplications(ReviewStage Stage, bool OnlyMine, int Page = 1, int Size = PageRequest.DefaultSize)
    : IQuery<PagedResult<TeacherApplicationListItem>>;

internal sealed class ListTeacherApplicationsHandler(ICurrentUser current, ITeacherReviewDirectory directory)
    : IQueryHandler<ListTeacherApplications, PagedResult<TeacherApplicationListItem>>
{
    public async Task<Result<PagedResult<TeacherApplicationListItem>>> Handle(ListTeacherApplications query, CancellationToken cancellationToken) =>
        await directory.ListAsync(query.Stage, current.RequiredUserId, query.OnlyMine, new PageRequest(query.Page, query.Size), cancellationToken);
}

// ---------------------------------------------------------------- detail

public sealed record ReviewerRef(Guid Id, string Name);

public sealed record ChecklistItem(ReviewCheck Check, bool Done);

public sealed record ReviewNoteItem(string Author, string Text, DateTimeOffset At);

public sealed record InterviewResponse(DateTimeOffset At, string MeetLink);

/// <param name="Actor">The applicant's or reviewer's name.</param>
public sealed record ReviewHistoryItem(ApplicationStatus Status, DateTimeOffset At, string Actor, bool ByApplicant, string? Note);

/// <param name="AssignedToYou">You may act on it (documents, checklist, interview, decisions).</param>
/// <param name="ApprovalBlockers">What still stands in the way of approval, in plain words; empty when it can be approved.</param>
public sealed record TeacherApplicationReview(
    Guid Id,
    ApplicationStatus Status,
    PersonName Applicant,
    DateTimeOffset? SubmittedAt,
    int Submissions,
    DateTimeOffset? DecidedAt,
    ReviewerRef? Reviewer,
    bool AssignedToYou,
    bool IsYourOwn,
    TeacherStatus TeacherStatus,
    TeacherDetailsResponse? Details,
    IReadOnlyList<TeacherCompetence> Competences,
    IReadOnlyList<TeacherDocumentItem> Documents,
    IReadOnlyList<RequiredDocument> RequiredDocuments,
    IReadOnlyList<ChecklistItem> Checklist,
    IReadOnlyList<ReviewNoteItem> Notes,
    InterviewResponse? Interview,
    IReadOnlyList<ReviewHistoryItem> History,
    IReadOnlyList<string> ApprovalBlockers);

public sealed record GetTeacherApplicationForReview(Guid ApplicationId) : IQuery<TeacherApplicationReview>;

internal sealed class GetTeacherApplicationForReviewHandler(ICurrentUser current, ITeacherRepository teachers, ITeacherReviewDirectory directory)
    : IQueryHandler<GetTeacherApplicationForReview, TeacherApplicationReview>
{
    public async Task<Result<TeacherApplicationReview>> Handle(GetTeacherApplicationForReview query, CancellationToken cancellationToken)
    {
        var application = await teachers.FindApplicationAsync(query.ApplicationId, cancellationToken);
        // Drafts are the applicant's own business until they submit.
        if (application is null || application.Submissions == 0)
        {
            return ReviewErrors.NotFound;
        }

        var profile = await teachers.FindProfileByUserAsync(application.TeacherUserId, cancellationToken);
        if (profile is null)
        {
            return ReviewErrors.NotFound;
        }

        return await Reviews.BuildAsync(current.RequiredUserId, application, profile, teachers, directory, cancellationToken);
    }
}

internal static class Reviews
{
    private static readonly Dictionary<ReviewCheck, string> CheckWords = new Dictionary<ReviewCheck, string>
    {
        [ReviewCheck.IdentityConfirmed] = "confirm the applicant's identity",
        [ReviewCheck.QualificationsConfirmed] = "confirm the qualifications",
        [ReviewCheck.TscConfirmed] = "confirm the TSC registration",
        [ReviewCheck.GoodConductConfirmed] = "confirm the certificate of good conduct",
        [ReviewCheck.CompetencesFit] = "confirm the subjects fit the applicant's training and experience",
    };

    public static IReadOnlyList<string> ApprovalBlockers(TeacherApplication application, TeacherProfile profile, IReadOnlyList<TeacherDocument> documents)
    {
        var blockers = new List<string>();
        var unaccepted = TeacherDocumentRequirements.For(profile)
            .Where(type => !documents.Any(d => d.Type == type && d.Status == TeacherDocumentStatus.Accepted))
            .ToList();
        if (unaccepted.Count > 0)
        {
            blockers.Add($"accept a document of each required kind ({unaccepted.Count} still to accept).");
        }

        var notTicked = TeacherApplication.ChecksFor(profile).Where(c => !application.Checks.Contains(c)).ToList();
        if (notTicked.Count > 0)
        {
            blockers.Add("tick the checklist: " + string.Join(", ", notTicked.Select(c => CheckWords[c])) + ".");
        }

        return blockers;
    }

    public static async Task<TeacherApplicationReview> BuildAsync(
        Guid viewerId, TeacherApplication application, TeacherProfile profile, ITeacherRepository teachers, ITeacherReviewDirectory directory,
        CancellationToken cancellationToken)
    {
        var documents = await teachers.ListDocumentsAsync(application.Id, cancellationToken);
        var people = await directory.NamesAsync(
            new[] { application.TeacherUserId }
                .Concat(application.AssignedReviewerId is { } r ? [r] : [])
                .Concat(application.History.Select(h => h.ActorUserId))
                .Concat(application.Notes.Select(n => n.AuthorUserId))
                .Distinct(),
            cancellationToken);
        string NameOf(Guid id) => people.TryGetValue(id, out var p) ? p.Name : "A former reviewer";

        var mine = application.AssignedReviewerId == viewerId;
        var applicant = people.GetValueOrDefault(application.TeacherUserId) ?? new PersonName("Applicant", string.Empty);
        return new TeacherApplicationReview(
            application.Id,
            application.Status,
            applicant,
            application.SubmittedAt,
            application.Submissions,
            application.DecidedAt,
            application.AssignedReviewerId is { } reviewer ? new ReviewerRef(reviewer, NameOf(reviewer)) : null,
            mine,
            application.TeacherUserId == viewerId,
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
            TeacherApplications.Requirements(profile, documents),
            TeacherApplication.ChecksFor(profile).Select(c => new ChecklistItem(c, application.Checks.Contains(c))).ToList(),
            application.Notes.OrderByDescending(n => n.At).Select(n => new ReviewNoteItem(NameOf(n.AuthorUserId), n.Text, n.At)).ToList(),
            application is { Status: ApplicationStatus.InterviewScheduled, InterviewAt: { } at, MeetLink: { } link } ? new InterviewResponse(at, link) : null,
            application.History
                .OrderByDescending(h => h.At)
                .Select(h => new ReviewHistoryItem(h.Status, h.At, NameOf(h.ActorUserId), h.ActorUserId == application.TeacherUserId, h.Note))
                .ToList(),
            ApprovalBlockers(application, profile, documents));
    }

    /// <summary>The application, if the caller is the reviewer it is assigned to.</summary>
    public static async Task<Result<(TeacherApplication Application, TeacherProfile Profile)>> AssignedAsync(
        Guid applicationId, ICurrentUser current, ITeacherRepository teachers, CancellationToken cancellationToken)
    {
        var application = await teachers.FindApplicationAsync(applicationId, cancellationToken);
        if (application is null || application.Submissions == 0)
        {
            return ReviewErrors.NotFound;
        }

        if (application.TeacherUserId == current.RequiredUserId)
        {
            return ApplicationErrors.OwnApplication;
        }

        if (application.AssignedReviewerId != current.RequiredUserId)
        {
            return ApplicationErrors.NotAssignedToYou;
        }

        var profile = await teachers.FindProfileByUserAsync(application.TeacherUserId, cancellationToken);
        return profile is null ? ReviewErrors.NotFound : (application, profile);
    }

    public static bool InReview(TeacherApplication application) =>
        application.Status is ApplicationStatus.UnderReview or ApplicationStatus.InterviewScheduled;
}

// ---------------------------------------------------------------- commands

/// <summary>Take the application: starts the review of a newly submitted one, or takes it over from another reviewer.</summary>
[Audited("teachers.application_assign")]
public sealed record AssignTeacherApplication(Guid ApplicationId) : ICommand<TeacherApplicationReview>;

internal sealed class AssignTeacherApplicationHandler(
    ICurrentUser current, ITeacherRepository teachers, ITeacherReviewDirectory directory, IAuditTrail audit, IClock clock)
    : ICommandHandler<AssignTeacherApplication, TeacherApplicationReview>
{
    public async Task<Result<TeacherApplicationReview>> Handle(AssignTeacherApplication command, CancellationToken cancellationToken)
    {
        var application = await teachers.FindApplicationAsync(command.ApplicationId, cancellationToken);
        var profile = application is null ? null : await teachers.FindProfileByUserAsync(application.TeacherUserId, cancellationToken);
        if (application is null || profile is null || application.Submissions == 0)
        {
            return ReviewErrors.NotFound;
        }

        var before = application.AssignedReviewerId;
        var assigned = application.AssignTo(current.RequiredUserId, clock.UtcNow);
        if (assigned.IsFailure)
        {
            return assigned.Error;
        }

        audit.Record("teachers.application_assign", nameof(TeacherApplication), application.Id.ToString(),
            before: new { Reviewer = before }, after: new { Reviewer = current.RequiredUserId, application.Status });
        return await Reviews.BuildAsync(current.RequiredUserId, application, profile, teachers, directory, cancellationToken);
    }
}

[Audited("teachers.document_review")]
public sealed record ReviewTeacherDocument(Guid ApplicationId, Guid DocumentId, bool Accepted, string? Note) : ICommand<TeacherApplicationReview>;

internal sealed class ReviewTeacherDocumentHandler(
    ICurrentUser current, ITeacherRepository teachers, ITeacherReviewDirectory directory, IAuditTrail audit, IClock clock)
    : ICommandHandler<ReviewTeacherDocument, TeacherApplicationReview>
{
    public async Task<Result<TeacherApplicationReview>> Handle(ReviewTeacherDocument command, CancellationToken cancellationToken)
    {
        var found = await Reviews.AssignedAsync(command.ApplicationId, current, teachers, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var (application, profile) = found.Value;
        if (!Reviews.InReview(application))
        {
            return ReviewErrors.NotInReview;
        }

        var document = await teachers.FindDocumentAsync(command.DocumentId, cancellationToken);
        if (document is null || document.ApplicationId != application.Id)
        {
            return TeacherErrors.DocumentNotFound;
        }

        var reviewed = document.Review(current.RequiredUserId, command.Accepted, command.Note, clock.UtcNow);
        if (reviewed.IsFailure)
        {
            return reviewed.Error;
        }

        audit.Record("teachers.document_review", nameof(TeacherDocument), document.Id.ToString(), after: new { document.Type, document.Status, document.ReviewNote });
        return await Reviews.BuildAsync(current.RequiredUserId, application, profile, teachers, directory, cancellationToken);
    }
}

[Audited("teachers.application_checklist")]
public sealed record SetTeacherApplicationChecklist(Guid ApplicationId, IReadOnlyList<ReviewCheck> Checks) : ICommand<TeacherApplicationReview>;

internal sealed class SetTeacherApplicationChecklistHandler(ICurrentUser current, ITeacherRepository teachers, ITeacherReviewDirectory directory)
    : ICommandHandler<SetTeacherApplicationChecklist, TeacherApplicationReview>
{
    public async Task<Result<TeacherApplicationReview>> Handle(SetTeacherApplicationChecklist command, CancellationToken cancellationToken)
    {
        var found = await Reviews.AssignedAsync(command.ApplicationId, current, teachers, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var (application, profile) = found.Value;
        if (!Reviews.InReview(application))
        {
            return ReviewErrors.NotInReview;
        }

        var applicable = TeacherApplication.ChecksFor(profile);
        application.SetChecks((command.Checks ?? []).Where(applicable.Contains));
        return await Reviews.BuildAsync(current.RequiredUserId, application, profile, teachers, directory, cancellationToken);
    }
}

/// <summary>An internal note. Any reviewer may add one, assigned or not; the applicant never sees them.</summary>
[Audited("teachers.application_note")]
public sealed record AddTeacherApplicationNote(Guid ApplicationId, string Text) : ICommand<TeacherApplicationReview>;

internal sealed class AddTeacherApplicationNoteHandler(
    ICurrentUser current, ITeacherRepository teachers, ITeacherReviewDirectory directory, IClock clock)
    : ICommandHandler<AddTeacherApplicationNote, TeacherApplicationReview>
{
    public async Task<Result<TeacherApplicationReview>> Handle(AddTeacherApplicationNote command, CancellationToken cancellationToken)
    {
        var application = await teachers.FindApplicationAsync(command.ApplicationId, cancellationToken);
        var profile = application is null ? null : await teachers.FindProfileByUserAsync(application.TeacherUserId, cancellationToken);
        if (application is null || profile is null || application.Submissions == 0)
        {
            return ReviewErrors.NotFound;
        }

        if (application.TeacherUserId == current.RequiredUserId)
        {
            return ApplicationErrors.OwnApplication;
        }

        var added = application.AddNote(current.RequiredUserId, command.Text, clock.UtcNow);
        return added.IsFailure
            ? added.Error
            : await Reviews.BuildAsync(current.RequiredUserId, application, profile, teachers, directory, cancellationToken);
    }
}

/// <param name="At">When the interview starts (stored in UTC; shown in Kenya time).</param>
[Audited("teachers.interview_schedule")]
public sealed record ScheduleTeacherInterview(Guid ApplicationId, DateTimeOffset At, string MeetLink) : ICommand<TeacherApplicationReview>;

internal sealed class ScheduleTeacherInterviewHandler(
    ICurrentUser current, ITeacherRepository teachers, ITeacherReviewDirectory directory, IClock clock)
    : ICommandHandler<ScheduleTeacherInterview, TeacherApplicationReview>
{
    public async Task<Result<TeacherApplicationReview>> Handle(ScheduleTeacherInterview command, CancellationToken cancellationToken)
    {
        var found = await Reviews.AssignedAsync(command.ApplicationId, current, teachers, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var (application, profile) = found.Value;
        var scheduled = application.ScheduleInterview(current.RequiredUserId, command.At, command.MeetLink, clock.UtcNow);
        return scheduled.IsFailure
            ? scheduled.Error
            : await Reviews.BuildAsync(current.RequiredUserId, application, profile, teachers, directory, cancellationToken);
    }
}

public enum ReviewDecision
{
    RequestChanges,
    Approve,
    Reject,
}

/// <param name="Note">What to change, or the reason for the decision. The applicant reads it.</param>
[Audited("teachers.application_decide")]
public sealed record DecideTeacherApplication(Guid ApplicationId, ReviewDecision Decision, string Note) : ICommand<TeacherApplicationReview>;

internal sealed class DecideTeacherApplicationValidator : AbstractValidator<DecideTeacherApplication>
{
    public DecideTeacherApplicationValidator()
    {
        RuleFor(c => c.Decision).IsInEnum();
        RuleFor(c => c.Note).Must(n => !string.IsNullOrWhiteSpace(n))
            .WithMessage("Explain the reason, so the applicant knows what to do.")
            .MaximumLength(TeacherApplication.MaxNoteLength).WithMessage($"Keep it to {TeacherApplication.MaxNoteLength} characters.");
    }
}

internal sealed class DecideTeacherApplicationHandler(
    ICurrentUser current, ITeacherRepository teachers, ITeacherReviewDirectory directory, IAuditTrail audit, IClock clock)
    : ICommandHandler<DecideTeacherApplication, TeacherApplicationReview>
{
    public async Task<Result<TeacherApplicationReview>> Handle(DecideTeacherApplication command, CancellationToken cancellationToken)
    {
        var found = await Reviews.AssignedAsync(command.ApplicationId, current, teachers, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error;
        }

        var (application, profile) = found.Value;
        var now = clock.UtcNow;
        Result decided;
        switch (command.Decision)
        {
            case ReviewDecision.Approve:
                var blockers = Reviews.ApprovalBlockers(application, profile, await teachers.ListDocumentsAsync(application.Id, cancellationToken));
                if (blockers.Count > 0 && Reviews.InReview(application))
                {
                    return ReviewErrors.ApprovalBlocked(blockers);
                }

                decided = application.Approve(current.RequiredUserId, command.Note, now);
                if (decided.IsSuccess)
                {
                    profile.MarkVerified();
                }

                break;
            case ReviewDecision.Reject:
                decided = application.Reject(current.RequiredUserId, command.Note, now);
                break;
            default:
                decided = application.RequestChanges(current.RequiredUserId, command.Note, now);
                break;
        }

        if (decided.IsFailure)
        {
            return decided.Error;
        }

        audit.Record("teachers.application_decide", nameof(TeacherApplication), application.Id.ToString(),
            after: new { Decision = command.Decision.ToString(), application.Status, Note = command.Note.Trim() });
        return await Reviews.BuildAsync(current.RequiredUserId, application, profile, teachers, directory, cancellationToken);
    }
}

// ---------------------------------------------------------------- emails to the applicant

/// <summary>After commit: tells the applicant each time their application moves on.</summary>
internal sealed class TellApplicantAboutApplication(ITeacherRepository teachers, ITeacherReviewDirectory directory, ITeacherEmails emails, INotifier notifier)
    : IDomainEventHandler<TeacherApplicationStatusChanged>, IDomainEventHandler<TeacherInterviewScheduled>
{
    public async Task Handle(TeacherApplicationStatusChanged domainEvent, CancellationToken cancellationToken)
    {
        var to = await RecipientAsync(domainEvent.TeacherUserId, cancellationToken);
        var application = await teachers.FindApplicationAsync(domainEvent.ApplicationId, cancellationToken);
        if (to is null || application is null)
        {
            return;
        }

        var note = application.History.LastOrDefault(h => h.Status == domainEvent.To)?.Note;
        var (subject, message) = domainEvent.To switch
        {
            ApplicationStatus.Submitted when domainEvent.From == ApplicationStatus.ChangesRequested => (
                "We've received your updated application",
                "Thank you for making the changes. Your reviewer will look at your application again and we'll email you when anything changes."),
            ApplicationStatus.Submitted => (
                "We've received your application to teach",
                "Thank you for applying to teach with Phronesis Homeschool. An academic reviewer will check your details and documents, and we'll email you when anything changes."),
            ApplicationStatus.UnderReview => (
                "A reviewer is checking your application",
                "An academic reviewer has started checking your application to teach. You don't need to do anything for now."),
            ApplicationStatus.ChangesRequested => (
                "Your application to teach needs some changes",
                "Our reviewer has asked for some changes before your application can go further. Make them, then submit your application again."),
            ApplicationStatus.Approved => (
                "Your application to teach has been approved",
                "Congratulations! Your application to teach with Phronesis Homeschool has been approved. Next, sign in to complete your onboarding."),
            ApplicationStatus.Rejected => (
                "Your application to teach was not approved",
                "Thank you for applying to teach with Phronesis Homeschool. After review, your application was not approved."),
            _ => (null, null),
        };

        // The interview has its own email, with the time and link.
        if (subject is null || message is null)
        {
            return;
        }

        await notifier.TellAsync(
            domainEvent, "teaching.application_" + domainEvent.To.ToString().ToLowerInvariant(), domainEvent.TeacherUserId, NotificationTopic.Teaching,
            subject, note is null ? message : $"{message} {note}", "/teach",
            ct => emails.SendApplicationUpdateAsync(to, subject, message, note, null, null, ct), cancellationToken);
    }

    public async Task Handle(TeacherInterviewScheduled domainEvent, CancellationToken cancellationToken)
    {
        var to = await RecipientAsync(domainEvent.TeacherUserId, cancellationToken);
        if (to is null)
        {
            return;
        }

        var (subject, message) = domainEvent.Rescheduled
            ? ("Your interview has moved", "Your interview with Phronesis Homeschool has a new time. Join with the Google Meet link below.")
            : ("You're invited to an interview", "Our reviewer would like to meet you for a short online interview about your application to teach. Join with the Google Meet link below.");
        await notifier.TellAsync(
            domainEvent, "teaching.interview_scheduled", domainEvent.TeacherUserId, NotificationTopic.Teaching, subject,
            $"{(domainEvent.Rescheduled ? "Your interview has a new time" : "Our reviewer would like to meet you for a short online interview")}: "
            + $"{domainEvent.InterviewAt.ToOffset(TimeSpan.FromHours(3)).ToString("ddd d MMM, h:mm tt", System.Globalization.CultureInfo.InvariantCulture)} EAT. The joining link is in your email.",
            "/teach",
            ct => emails.SendApplicationUpdateAsync(to, subject, message, null, domainEvent.InterviewAt, domainEvent.MeetLink, ct), cancellationToken);
    }

    private async Task<EmailRecipient?> RecipientAsync(Guid userId, CancellationToken cancellationToken) =>
        (await directory.NamesAsync([userId], cancellationToken)).TryGetValue(userId, out var p) ? new EmailRecipient(p.Email, p.Name) : null;
}
