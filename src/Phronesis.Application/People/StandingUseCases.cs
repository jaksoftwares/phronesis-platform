using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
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
internal sealed class TellTeacherAboutStanding(
    ITeacherReviewDirectory directory, ITeacherEmails emails, INotifier notifier, IPlatformConfiguration platform)
    : IDomainEventHandler<TeacherStandingChanged>
{
    public async Task Handle(TeacherStandingChanged domainEvent, CancellationToken cancellationToken)
    {
        if (!(await directory.NamesAsync([domainEvent.TeacherUserId], cancellationToken)).TryGetValue(domainEvent.TeacherUserId, out var person))
        {
            return;
        }

        var lifted = domainEvent.From == TeacherStatus.Suspended && domainEvent.To != TeacherStatus.Revoked;
        var text = (await platform.WordingsAsync(cancellationToken)).Of((lifted ? TeacherStatus.Verified : domainEvent.To) switch
        {
            TeacherStatus.Suspended => NoticeTemplates.StandingSuspended,
            TeacherStatus.Revoked => NoticeTemplates.StandingRevoked,
            TeacherStatus.Active => NoticeTemplates.StandingActive,
            _ => NoticeTemplates.StandingReinstated,
        });
        await notifier.TellAsync(
            domainEvent, lifted ? "teaching.standing_reinstated" : "teaching.standing_" + domainEvent.To.ToString().ToLowerInvariant(), domainEvent.TeacherUserId, NotificationTopic.Teaching, text.Title,
            string.IsNullOrWhiteSpace(domainEvent.Reason) ? text.Message : $"{text.Message} {domainEvent.Reason}", "/teach",
            ct => emails.SendApplicationUpdateAsync(new EmailRecipient(person.Email, person.Name), text.Title, text.Email, domainEvent.Reason, null, null, ct),
            cancellationToken);
    }
}
