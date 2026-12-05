using System.Text.RegularExpressions;
using Phronesis.Domain.Common;

namespace Phronesis.Domain.People;

/// <summary>
/// Where a teacher stands with Phronesis. Kept apart from the account status and from the application's
/// review status (business rules: "account, verification and subscription status are separate fields").
/// </summary>
public enum TeacherStatus
{
    /// <summary>Filling in or waiting on an application.</summary>
    Applicant,

    /// <summary>Application approved; agreement and onboarding fee still to do.</summary>
    Verified,

    /// <summary>Agreement accepted; onboarding fee pending (Phase 7).</summary>
    Onboarding,

    /// <summary>May teach and publish.</summary>
    Active,

    Suspended,

    Revoked,
}

/// <summary>A qualification as the applicant states it. The certificate itself is uploaded as a document.</summary>
public sealed record TeacherQualification(string Title, string Institution, int YearCompleted);

/// <summary>A grade and subject the teacher offers to teach. Subject codes come from the curriculum catalogue (D-021).</summary>
public sealed record TeacherCompetence(int Grade, string SubjectCode);

/// <summary>
/// A teacher's professional details: who they are, what they studied, what they can teach and where they
/// are. Created with the first save of an application and kept for as long as the person teaches.
/// </summary>
public sealed partial class TeacherProfile : AggregateRoot
{
    public const int MinimumAge = 18;
    public const int MaxBioLength = 2000;
    public const int MaxQualifications = 10;
    public const int MaxCompetences = 30;
    public const int MaxTextLength = 150;
    public const int MaxReasonLength = 1000;

    private readonly List<TeacherQualification> _qualifications = [];
    private readonly List<TeacherCompetence> _competences = [];

    private TeacherProfile()
    {
    }

    private TeacherProfile(Guid userId)
    {
        UserId = userId;
        Status = TeacherStatus.Applicant;
    }

    public Guid UserId { get; private set; }

    public DateOnly DateOfBirth { get; private set; }

    /// <summary>Official county code, 1 to 47.</summary>
    public int CountyCode { get; private set; }

    /// <summary>In international form, e.g. <c>+254712345678</c>.</summary>
    public string PhoneNumber { get; private set; } = string.Empty;

    /// <summary>A short introduction, shown to reviewers and later to learners.</summary>
    public string Bio { get; private set; } = string.Empty;

    public int YearsOfExperience { get; private set; }

    /// <summary>Teachers Service Commission number, if registered. Checked against the uploaded certificate.</summary>
    public string? TscNumber { get; private set; }

    public IReadOnlyList<TeacherQualification> Qualifications => _qualifications.AsReadOnly();

    public IReadOnlyList<TeacherCompetence> Competences => _competences.AsReadOnly();

    public TeacherStatus Status { get; private set; }

    /// <summary>The teacher agreement version accepted at onboarding (the acceptance itself is kept with the legal documents).</summary>
    public int? AgreementVersion { get; private set; }

    public DateTimeOffset? AgreementAcceptedAt { get; private set; }

    /// <summary>Recorded when the onboarding fee is confirmed (Phase 7 payments).</summary>
    public DateTimeOffset? OnboardingFeePaidAt { get; private set; }

    /// <summary>The reason given for the latest suspension, reinstatement or revocation.</summary>
    public string? StandingReason { get; private set; }

    public DateTimeOffset? StandingChangedAt { get; private set; }

    public Guid? StandingChangedBy { get; private set; }

    /// <summary>Where the teacher stood before a suspension, so reinstating returns them there.</summary>
    public TeacherStatus? StatusBeforeSuspension { get; private set; }

    /// <summary>Teaching and publishing need an active teacher (business rules: verification and onboarding complete).</summary>
    public bool CanTeach => Status == TeacherStatus.Active;

    /// <summary>Suspended or revoked: the teacher can't change anything until reinstated.</summary>
    public bool IsBlocked => Status is TeacherStatus.Suspended or TeacherStatus.Revoked;

    public static TeacherProfile Start(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A teacher profile belongs to an account.", nameof(userId));
        }

        return new TeacherProfile(userId);
    }

    /// <summary>True once the profile step has been saved.</summary>
    public bool HasDetails => !string.IsNullOrEmpty(PhoneNumber);

    public bool HasCompetences => _competences.Count > 0;

    /// <param name="today">The date in Kenya, for the age check.</param>
    public Result UpdateDetails(
        DateOnly dateOfBirth, int countyCode, string phoneNumber, string bio, int yearsOfExperience, string? tscNumber,
        IEnumerable<TeacherQualification> qualifications, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(qualifications);
        var errors = new Dictionary<string, string[]>();
        if (dateOfBirth > today.AddYears(-MinimumAge) || dateOfBirth < today.AddYears(-100))
        {
            errors["dateOfBirth"] = [$"Check the date of birth. Teachers must be at least {MinimumAge}."];
        }

        var phone = KenyanPhoneNumber.Normalize(phoneNumber);
        if (phone is null)
        {
            errors["phoneNumber"] = ["Enter a Kenyan mobile number, e.g. 0712 345 678."];
        }

        var tsc = string.IsNullOrWhiteSpace(tscNumber) ? null : Whitespace().Replace(tscNumber, string.Empty);
        if (tsc is not null && !TscFormat().IsMatch(tsc))
        {
            errors["tscNumber"] = ["Enter your TSC number as it appears on your certificate (digits only), or leave it blank."];
        }

        var list = qualifications
            .Select(q => q with { Title = q.Title?.Trim() ?? string.Empty, Institution = q.Institution?.Trim() ?? string.Empty })
            .ToList();
        if (list.Count == 0)
        {
            errors["qualifications"] = ["Add at least one qualification."];
        }
        else if (list.Exists(q => q.YearCompleted < 1950 || q.YearCompleted > today.Year))
        {
            errors["qualifications"] = ["Check the year each qualification was completed."];
        }

        if (errors.Count > 0)
        {
            return Result.Failure(new ValidationError(errors));
        }

        DateOfBirth = dateOfBirth;
        CountyCode = countyCode;
        PhoneNumber = phone!;
        Bio = bio.Trim();
        YearsOfExperience = yearsOfExperience;
        TscNumber = tsc;
        _qualifications.Clear();
        _qualifications.AddRange(list);
        return Result.Success();
    }

    /// <summary>The application was approved: agreement and onboarding come next.</summary>
    public void MarkVerified()
    {
        if (Status == TeacherStatus.Applicant)
        {
            Status = TeacherStatus.Verified;
        }
    }

    /// <summary>The approved teacher accepts the teacher agreement; onboarding then waits for the fee.</summary>
    public Result AcceptAgreement(int version, DateTimeOffset at)
    {
        if (Status != TeacherStatus.Verified)
        {
            return Result.Failure(TeacherStandingErrors.NotAwaitingAgreement);
        }

        AgreementVersion = version;
        AgreementAcceptedAt = at;
        Status = TeacherStatus.Onboarding;
        TryActivate(at);
        return Result.Success();
    }

    /// <summary>The onboarding fee was confirmed (Phase 7). Activates the teacher once the agreement is accepted too.</summary>
    public void RecordOnboardingFee(DateTimeOffset at)
    {
        OnboardingFeePaidAt ??= at;
        TryActivate(at);
    }

    public Result Suspend(Guid by, string reason, DateTimeOffset at)
    {
        if (Status is not (TeacherStatus.Verified or TeacherStatus.Onboarding or TeacherStatus.Active))
        {
            return Result.Failure(TeacherStandingErrors.CannotSuspend);
        }

        StatusBeforeSuspension = Status;
        return ChangeStanding(TeacherStatus.Suspended, by, reason, at);
    }

    public Result Reinstate(Guid by, string reason, DateTimeOffset at)
    {
        if (Status != TeacherStatus.Suspended || StatusBeforeSuspension is not { } previous)
        {
            return Result.Failure(TeacherStandingErrors.NotSuspended);
        }

        StatusBeforeSuspension = null;
        var changed = ChangeStanding(previous, by, reason, at);
        if (changed.IsSuccess)
        {
            // The fee may have been confirmed during the suspension.
            TryActivate(at);
        }

        return changed;
    }

    /// <summary>Permanent. The teacher keeps their account but can never teach on Phronesis again.</summary>
    public Result Revoke(Guid by, string reason, DateTimeOffset at)
    {
        if (Status is TeacherStatus.Applicant or TeacherStatus.Revoked)
        {
            return Result.Failure(TeacherStandingErrors.CannotRevoke);
        }

        StatusBeforeSuspension = null;
        return ChangeStanding(TeacherStatus.Revoked, by, reason, at);
    }

    private Result ChangeStanding(TeacherStatus to, Guid by, string reason, DateTimeOffset at)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return Result.Failure(TeacherStandingErrors.ReasonRequired);
        }

        var from = Status;
        Status = to;
        StandingReason = trimmed[..Math.Min(trimmed.Length, MaxReasonLength)];
        StandingChangedAt = at;
        StandingChangedBy = by;
        Raise(new TeacherStandingChanged(UserId, from, to, StandingReason, at));
        return Result.Success();
    }

    private void TryActivate(DateTimeOffset at)
    {
        if (Status == TeacherStatus.Onboarding && AgreementAcceptedAt is not null && OnboardingFeePaidAt is not null)
        {
            Status = TeacherStatus.Active;
            Raise(new TeacherStandingChanged(UserId, TeacherStatus.Onboarding, TeacherStatus.Active, null, at));
        }
    }

    public void SetCompetences(IEnumerable<TeacherCompetence> competences)
    {
        ArgumentNullException.ThrowIfNull(competences);
        _competences.Clear();
        _competences.AddRange(competences.Distinct().OrderBy(c => c.Grade).ThenBy(c => c.SubjectCode, StringComparer.Ordinal));
    }

    [GeneratedRegex(@"\s")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^\d{4,10}$")]
    private static partial Regex TscFormat();
}

public static class TeacherStandingErrors
{
    public static readonly Error NotAwaitingAgreement = Error.Conflict(
        "people.teacher_not_awaiting_agreement", "The teacher agreement is accepted once your application is approved.");

    public static readonly Error CannotSuspend = Error.Conflict(
        "people.teacher_cannot_suspend", "Only approved teachers can be suspended.");

    public static readonly Error NotSuspended = Error.Conflict(
        "people.teacher_not_suspended", "This teacher isn't suspended.");

    public static readonly Error CannotRevoke = Error.Conflict(
        "people.teacher_cannot_revoke", "Only approved teachers can have their approval revoked; reject an application instead.");

    public static readonly ValidationError ReasonRequired = new(new Dictionary<string, string[]>
    {
        ["reason"] = ["Give the reason. The teacher is told, and it is kept in the record."],
    });
}

/// <param name="Reason">Null when the change follows from onboarding (becoming active).</param>
public sealed record TeacherStandingChanged(Guid TeacherUserId, TeacherStatus From, TeacherStatus To, string? Reason, DateTimeOffset At) : DomainEvent(At);
