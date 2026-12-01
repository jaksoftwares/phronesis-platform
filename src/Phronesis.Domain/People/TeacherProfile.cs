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
