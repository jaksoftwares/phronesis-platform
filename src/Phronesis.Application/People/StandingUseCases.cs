using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;
using Phronesis.Domain.People;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Application.People;

public static class StandingErrors
{
    public static readonly Error NotATeacher =
        Error.NotFound("people.teacher_not_found", "This person has no teacher profile.");

    public static readonly Error Yourself = Error.Forbidden(
        "people.teacher_standing_self", "You can't change your own standing as a teacher.");
}

/// <param name="ChangedBy">Who made the latest standing change.</param>
public sealed record TeacherStandingResponse(
    Guid UserId,
    TeacherStatus Status,
    bool CanTeach,
    DateTimeOffset? AgreementAcceptedAt,
    DateTimeOffset? OnboardingFeePaidAt,
    string? Reason,
    DateTimeOffset? ChangedAt,
    string? ChangedBy,
    bool CanSuspend,
    bool CanReinstate,
    bool CanRevoke);

public sealed record GetTeacherStanding(Guid UserId) : IQuery<TeacherStandingResponse>;

internal sealed class GetTeacherStandingHandler(ITeacherRepository teachers, ITeacherReviewDirectory directory)
    : IQueryHandler<GetTeacherStanding, TeacherStandingResponse>
{
    public async Task<Result<TeacherStandingResponse>> Handle(GetTeacherStanding query, CancellationToken cancellationToken) =>
        await teachers.FindProfileByUserAsync(query.UserId, cancellationToken) is { } profile
            ? await Standing.ToResponseAsync(profile, directory, cancellationToken)
            : StandingErrors.NotATeacher;
}

internal static class Standing
{
    public static async Task<TeacherStandingResponse> ToResponseAsync(TeacherProfile p, ITeacherReviewDirectory directory, CancellationToken cancellationToken)
    {
        var by = p.StandingChangedBy is { } id ? (await directory.NamesAsync([id], cancellationToken)).GetValueOrDefault(id)?.Name : null;
        return new TeacherStandingResponse(
            p.UserId, p.Status, p.CanTeach, p.AgreementAcceptedAt, p.OnboardingFeePaidAt, p.StandingReason, p.StandingChangedAt, by,
            p.Status is TeacherStatus.Verified or TeacherStatus.Onboarding or TeacherStatus.Active,
            p.Status == TeacherStatus.Suspended,
            p.Status is not (TeacherStatus.Applicant or TeacherStatus.Revoked));
    }
}

public enum StandingAction
{
    Suspend,
    Reinstate,
    Revoke,
}

/// <param name="Reason">Told to the teacher and kept in the record.</param>
[Audited("teachers.standing_change")]
public sealed record ChangeTeacherStanding(Guid UserId, StandingAction Action, string Reason) : ICommand<TeacherStandingResponse>;

internal sealed class ChangeTeacherStandingValidator : AbstractValidator<ChangeTeacherStanding>
{
    public ChangeTeacherStandingValidator()
    {
        RuleFor(c => c.Action).IsInEnum();
        RuleFor(c => c.Reason).Must(r => !string.IsNullOrWhiteSpace(r))
            .WithMessage("Give the reason. The teacher is told, and it is kept in the record.")
            .MaximumLength(TeacherProfile.MaxReasonLength).WithMessage($"Keep it to {TeacherProfile.MaxReasonLength} characters.");
    }
}

internal sealed class ChangeTeacherStandingHandler(
    ICurrentUser current, ITeacherRepository teachers, ITeacherReviewDirectory directory, IAuditTrail audit, IClock clock)
    : ICommandHandler<ChangeTeacherStanding, TeacherStandingResponse>
{
    public async Task<Result<TeacherStandingResponse>> Handle(ChangeTeacherStanding command, CancellationToken cancellationToken)
    {
        if (command.UserId == current.RequiredUserId)
        {
            return StandingErrors.Yourself;
        }

        var profile = await teachers.FindProfileByUserAsync(command.UserId, cancellationToken);
        if (profile is null)
        {
            return StandingErrors.NotATeacher;
        }

        var before = profile.Status;
        var now = clock.UtcNow;
        var changed = command.Action switch
        {
            StandingAction.Suspend => profile.Suspend(current.RequiredUserId, command.Reason, now),
            StandingAction.Reinstate => profile.Reinstate(current.RequiredUserId, command.Reason, now),
            _ => profile.Revoke(current.RequiredUserId, command.Reason, now),
        };
        if (changed.IsFailure)
        {
            return changed.Error;
        }

        audit.Record("teachers.standing_change", "Teacher", profile.UserId.ToString(),
            before: new { Status = before }, after: new { profile.Status, Reason = profile.StandingReason });
        return await Standing.ToResponseAsync(profile, directory, cancellationToken);
    }
}

/// <summary>After commit: tells the teacher about a change to their standing.</summary>
internal sealed class TellTeacherAboutStanding(ITeacherReviewDirectory directory, ITeacherEmails emails, INotifier notifier)
    : IDomainEventHandler<TeacherStandingChanged>
{
    public async Task Handle(TeacherStandingChanged domainEvent, CancellationToken cancellationToken)
    {
        if (!(await directory.NamesAsync([domainEvent.TeacherUserId], cancellationToken)).TryGetValue(domainEvent.TeacherUserId, out var person))
        {
            return;
        }

        var lifted = domainEvent.From == TeacherStatus.Suspended && domainEvent.To != TeacherStatus.Revoked;
        var (subject, message) = (lifted ? TeacherStatus.Verified : domainEvent.To) switch
        {
            TeacherStatus.Suspended => (
                "Your teaching on Phronesis is suspended",
                "Your teaching account on Phronesis Homeschool has been suspended. You can still sign in, but you can't teach or change your teacher details until the suspension is lifted."),
            TeacherStatus.Revoked => (
                "Your approval to teach on Phronesis has been revoked",
                "Your approval to teach on Phronesis Homeschool has been revoked. You can still sign in to your account, but you can no longer teach on Phronesis."),
            TeacherStatus.Active => (
                "You're ready to teach on Phronesis",
                "Your onboarding is complete and you can now teach on Phronesis Homeschool."),
            _ => (
                "Your suspension has been lifted",
                "The suspension on your teaching account has been lifted. You can carry on where you left off."),
        };
        await notifier.TellAsync(
            domainEvent, lifted ? "teaching.standing_reinstated" : "teaching.standing_" + domainEvent.To.ToString().ToLowerInvariant(), domainEvent.TeacherUserId, NotificationTopic.Teaching, subject,
            string.IsNullOrWhiteSpace(domainEvent.Reason) ? message : $"{message} {domainEvent.Reason}", "/teach",
            ct => emails.SendApplicationUpdateAsync(new EmailRecipient(person.Email, person.Name), subject, message, domainEvent.Reason, null, null, ct),
            cancellationToken);
    }
}
