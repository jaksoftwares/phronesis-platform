using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Administration;
using Phronesis.Application.Identity;
using Phronesis.Application.Notifications;
using Phronesis.Domain.Common;
using Phronesis.Domain.Notifications;
using Phronesis.Domain.People;
using EmailAddress = Phronesis.Domain.Identity.EmailAddress;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Application.People;

public interface IGuardianLinkRepository
{
    Task<LearnerProfile?> FindLearnerAsync(Guid learnerId, CancellationToken cancellationToken);

    Task<GuardianLink?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<GuardianLink?> FindByTokenAsync(string tokenHash, CancellationToken cancellationToken);

    /// <summary>Active links of the learner (for consent and the primary payer).</summary>
    Task<IReadOnlyList<GuardianLink>> ActiveForLearnerAsync(Guid learnerId, CancellationToken cancellationToken);

    Task<bool> ActiveLinkExistsAsync(Guid learnerId, Guid guardianUserId, CancellationToken cancellationToken);

    /// <summary>Open invitations sent by this guardian or learner, to cap how many can be outstanding.</summary>
    Task<int> PendingSentByGuardianAsync(Guid guardianUserId, DateTimeOffset at, CancellationToken cancellationToken);

    Task<int> PendingSentByLearnerAsync(Guid learnerId, DateTimeOffset at, CancellationToken cancellationToken);

    void Add(GuardianLink link);
}

public sealed record LinkedLearnerItem(
    Guid LinkId,
    LinkStatus Status,
    string? InvitedEmail,
    DateTimeOffset? ExpiresAt,
    Guid? LearnerId,
    string? Name,
    string? AdmissionNumber,
    int? Grade,
    bool? IsMinor,
    Relationship? Relationship,
    bool IsPrimaryPayer,
    GuardianVisibility Visibility);

public sealed record LinkedGuardianItem(
    Guid LinkId,
    LinkStatus Status,
    string? InvitedEmail,
    DateTimeOffset? ExpiresAt,
    string? Name,
    string? Email,
    Relationship? Relationship,
    bool IsPrimaryPayer,
    GuardianVisibility Visibility,
    DateTimeOffset? ConsentGivenAt);

/// <summary>Read side for the Family portal and the learner's guardian list. Leaves out ended links and expired invitations.</summary>
public interface IGuardianLinkDirectory
{
    Task<IReadOnlyList<LinkedLearnerItem>> LearnersOfAsync(Guid guardianUserId, DateTimeOffset at, CancellationToken cancellationToken);

    Task<IReadOnlyList<LinkedGuardianItem>> GuardiansOfAsync(Guid learnerId, DateTimeOffset at, CancellationToken cancellationToken);
}

/// <summary>Link emails (Razor templates in Infrastructure), sent from outbox handlers only.</summary>
public interface ILinkEmails
{
    Task SendInvitationAsync(EmailRecipient to, string inviterName, LinkInitiator initiator, Uri link, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    Task SendNoticeAsync(EmailRecipient to, string subject, string message, Uri accountLink, CancellationToken cancellationToken);
}

public interface IPeopleLinks
{
    Uri AcceptLink(string token);

    /// <summary>Where each side manages its links: the Family portal for guardians, the account area for learners.</summary>
    Uri ManageLinks(LinkInitiator side);
}

public static class LinkUseCaseErrors
{
    public static readonly Error NotFound = Error.NotFound("people.link_not_found", "There is no such link.");

    public static readonly Error NoLearnerProfile =
        Error.Conflict("people.no_learner_profile", "Fill in your learner details first.");

    public static readonly Error NoGuardianProfile =
        Error.Conflict("people.no_guardian_profile", "Fill in your parent or guardian details first.");

    public static readonly Error OwnAddress = new ValidationError(new Dictionary<string, string[]>
    {
        ["email"] = ["Enter the other person's email address, not your own."],
    });

    public static Error TooManyOpen(int limit) => Error.Conflict(
        "people.too_many_invitations",
        $"You have {limit} {(limit == 1 ? "invitation" : "invitations")} waiting. Withdraw some, or wait for them to be accepted.");

    public static readonly Error WrongAccount = Error.Forbidden(
        "people.link_wrong_account",
        "This invitation was sent to a different email address. Sign in with that address to accept it.");

    public static readonly Error WrongRole = Error.Forbidden(
        "people.link_wrong_role",
        "This invitation is for a different kind of account. Learner invitations are accepted by learners, and guardian invitations by parents or guardians.");

    public static readonly Error AlreadyLinked = Error.Conflict("people.already_linked", "You're already linked to each other.");

    public static readonly Error ConsentRequired = new ValidationError(new Dictionary<string, string[]>
    {
        ["consent"] = ["Tick the box to give your consent."],
    });

    public static readonly Error RelationshipRequired = new ValidationError(new Dictionary<string, string[]>
    {
        ["relationship"] = ["Say how you're related to the learner."],
    });

    public static readonly Error MinorCannotEndLink = Error.Forbidden(
        "people.minor_cannot_end_link",
        "While you're under 18, a link with a parent or guardian can only be removed by them or by Phronesis support.");

    public static readonly Error ConsentMissing = Error.Forbidden(
        "people.guardian_consent_required",
        "Because you're under 18, a parent or guardian needs to link to your account and give consent first.");
}

/// <summary>
/// D-020 as one check: a learner under 18 needs an active link with a guardian who gave consent. Purchases
/// (Phase 7) and live classes (Phase 8) call this before going ahead.
/// </summary>
public sealed class GuardianConsent(IGuardianLinkRepository links)
{
    public async Task<Error?> CheckAsync(LearnerProfile learner, DateOnly today, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(learner);
        if (!learner.IsMinorOn(today))
        {
            return null;
        }

        var active = await links.ActiveForLearnerAsync(learner.Id, cancellationToken);
        return active.Any(l => l.HasConsent) ? null : LinkUseCaseErrors.ConsentMissing;
    }
}

// ---------------------------------------------------------------- guardian side (Family portal)

public sealed record ListLinkedLearners : IQuery<IReadOnlyList<LinkedLearnerItem>>;

internal sealed class ListLinkedLearnersHandler(ICurrentUser current, IGuardianLinkDirectory directory, IClock clock)
    : IQueryHandler<ListLinkedLearners, IReadOnlyList<LinkedLearnerItem>>
{
    public async Task<Result<IReadOnlyList<LinkedLearnerItem>>> Handle(ListLinkedLearners query, CancellationToken cancellationToken) =>
        Result.Success(await directory.LearnersOfAsync(current.RequiredUserId, clock.UtcNow, cancellationToken));
}

/// <summary>A guardian invites a learner by email, giving consent and their relationship now.</summary>
public sealed record InviteLearner(string Email, Relationship Relationship, bool IsPrimaryPayer, bool Consent) : ICommand<Unit>;

internal sealed class InviteLearnerValidator : AbstractValidator<InviteLearner>
{
    public InviteLearnerValidator()
    {
        RuleFor(c => c.Email).NotEmpty().WithMessage("Enter the learner's email address.")
            .Must(e => EmailAddress.Create(e).IsSuccess).WithMessage("Enter a valid email address.");
        RuleFor(c => c.Relationship).IsInEnum().WithMessage("Say how you're related to the learner.");
        RuleFor(c => c.Consent).Equal(true).WithMessage("Tick the box to give your consent.");
    }
}

internal sealed class InviteLearnerHandler(
    ICurrentUser current, IIdentityRepository identity, IPeopleRepository people, IGuardianLinkRepository links, IPlatformConfiguration platform, IClock clock)
    : ICommandHandler<InviteLearner, Unit>
{
    public async Task<Result<Unit>> Handle(InviteLearner command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var me = await identity.FindUserAsync(current.RequiredUserId, cancellationToken);
        if (me is null || await people.FindGuardianByUserAsync(me.Id, cancellationToken) is null)
        {
            return LinkUseCaseErrors.NoGuardianProfile;
        }

        var email = EmailAddress.Create(command.Email).Value;
        if (email.Normalized == me.NormalizedEmail)
        {
            return LinkUseCaseErrors.OwnAddress;
        }

        var limit = await platform.SettingAsync(SystemSettings.OpenInvitations, cancellationToken);
        if (await links.PendingSentByGuardianAsync(me.Id, now, cancellationToken) >= limit)
        {
            return LinkUseCaseErrors.TooManyOpen(limit);
        }

        links.Add(GuardianLink.InviteLearner(me.Id, email.Value, command.Relationship, command.IsPrimaryPayer, now));
        return Unit.Value;
    }
}

public sealed record UpdateLearnerLink(Guid LinkId, Relationship Relationship, bool IsPrimaryPayer) : ICommand<Unit>;

internal sealed class UpdateLearnerLinkHandler(ICurrentUser current, IGuardianLinkRepository links)
    : ICommandHandler<UpdateLearnerLink, Unit>
{
    public async Task<Result<Unit>> Handle(UpdateLearnerLink command, CancellationToken cancellationToken)
    {
        var link = await links.FindAsync(command.LinkId, cancellationToken);
        if (link is null || link.GuardianUserId != current.RequiredUserId || !link.IsActive || !Enum.IsDefined(command.Relationship))
        {
            return LinkUseCaseErrors.NotFound;
        }

        link.ChangeRelationship(command.Relationship);
        await PrimaryPayer.SetAsync(links, link, command.IsPrimaryPayer, cancellationToken);
        return Unit.Value;
    }
}

public sealed record EndLearnerLink(Guid LinkId) : ICommand<Unit>;

internal sealed class EndLearnerLinkHandler(ICurrentUser current, IGuardianLinkRepository links, IClock clock)
    : ICommandHandler<EndLearnerLink, Unit>
{
    public async Task<Result<Unit>> Handle(EndLearnerLink command, CancellationToken cancellationToken)
    {
        var link = await links.FindAsync(command.LinkId, cancellationToken);
        if (link is null || link.GuardianUserId != current.RequiredUserId || !link.End(current.RequiredUserId, clock.UtcNow))
        {
            return LinkUseCaseErrors.NotFound;
        }

        return Unit.Value;
    }
}

// ---------------------------------------------------------------- learner side

public sealed record ListMyGuardians : IQuery<IReadOnlyList<LinkedGuardianItem>>;

internal sealed class ListMyGuardiansHandler(ICurrentUser current, IPeopleRepository people, IGuardianLinkDirectory directory, IClock clock)
    : IQueryHandler<ListMyGuardians, IReadOnlyList<LinkedGuardianItem>>
{
    public async Task<Result<IReadOnlyList<LinkedGuardianItem>>> Handle(ListMyGuardians query, CancellationToken cancellationToken) =>
        await people.FindLearnerByUserAsync(current.RequiredUserId, cancellationToken) is { } learner
            ? Result.Success(await directory.GuardiansOfAsync(learner.Id, clock.UtcNow, cancellationToken))
            : LinkUseCaseErrors.NoLearnerProfile;
}

public sealed record InviteGuardian(string Email) : ICommand<Unit>;

internal sealed class InviteGuardianValidator : AbstractValidator<InviteGuardian>
{
    public InviteGuardianValidator() =>
        RuleFor(c => c.Email).NotEmpty().WithMessage("Enter your parent's or guardian's email address.")
            .Must(e => EmailAddress.Create(e).IsSuccess).WithMessage("Enter a valid email address.");
}

internal sealed class InviteGuardianHandler(
    ICurrentUser current, IIdentityRepository identity, IPeopleRepository people, IGuardianLinkRepository links, IPlatformConfiguration platform, IClock clock)
    : ICommandHandler<InviteGuardian, Unit>
{
    public async Task<Result<Unit>> Handle(InviteGuardian command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var me = await identity.FindUserAsync(current.RequiredUserId, cancellationToken);
        var learner = me is null ? null : await people.FindLearnerByUserAsync(me.Id, cancellationToken);
        if (me is null || learner is null)
        {
            return LinkUseCaseErrors.NoLearnerProfile;
        }

        var email = EmailAddress.Create(command.Email).Value;
        if (email.Normalized == me.NormalizedEmail)
        {
            return LinkUseCaseErrors.OwnAddress;
        }

        var limit = await platform.SettingAsync(SystemSettings.OpenInvitations, cancellationToken);
        if (await links.PendingSentByLearnerAsync(learner.Id, now, cancellationToken) >= limit)
        {
            return LinkUseCaseErrors.TooManyOpen(limit);
        }

        links.Add(GuardianLink.InviteGuardian(learner.Id, email.Value, now));
        return Unit.Value;
    }
}

/// <summary>An adult learner chooses what a linked guardian sees.</summary>
public sealed record ChangeGuardianVisibility(Guid LinkId, bool Progress, bool Attendance, bool Payments) : ICommand<Unit>;

internal sealed class ChangeGuardianVisibilityHandler(ICurrentUser current, IPeopleRepository people, IGuardianLinkRepository links, IClock clock)
    : ICommandHandler<ChangeGuardianVisibility, Unit>
{
    public async Task<Result<Unit>> Handle(ChangeGuardianVisibility command, CancellationToken cancellationToken)
    {
        var learner = await people.FindLearnerByUserAsync(current.RequiredUserId, cancellationToken);
        var link = await links.FindAsync(command.LinkId, cancellationToken);
        if (learner is null || link is null || link.LearnerId != learner.Id || !link.IsActive)
        {
            return LinkUseCaseErrors.NotFound;
        }

        var changed = link.ChangeVisibility(
            new GuardianVisibility(command.Progress, command.Attendance, command.Payments), learner.IsMinorOn(KenyaTime.Today(clock.UtcNow)));
        return changed.IsFailure ? changed.Error : Unit.Value;
    }
}

/// <summary>A learner withdraws their own invitation, or (from 18) ends a link with a guardian.</summary>
public sealed record EndGuardianLink(Guid LinkId) : ICommand<Unit>;

internal sealed class EndGuardianLinkHandler(ICurrentUser current, IPeopleRepository people, IGuardianLinkRepository links, IClock clock)
    : ICommandHandler<EndGuardianLink, Unit>
{
    public async Task<Result<Unit>> Handle(EndGuardianLink command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var learner = await people.FindLearnerByUserAsync(current.RequiredUserId, cancellationToken);
        var link = await links.FindAsync(command.LinkId, cancellationToken);
        if (learner is null || link is null || link.LearnerId != learner.Id || link.Status == LinkStatus.Ended)
        {
            return LinkUseCaseErrors.NotFound;
        }

        // Safeguarding: a minor can withdraw an unanswered invitation, but not remove a guardian.
        if (link.IsActive && learner.IsMinorOn(KenyaTime.Today(now)))
        {
            return LinkUseCaseErrors.MinorCannotEndLink;
        }

        link.End(current.RequiredUserId, now);
        return Unit.Value;
    }
}

// ---------------------------------------------------------------- accepting (either side, signed in)

/// <param name="InvitedBy">The inviter's name.</param>
/// <param name="ForThisAccount">Whether the signed-in account's address is the one invited.</param>
public sealed record LinkPreview(string InvitedBy, LinkInitiator Initiator, DateTimeOffset ExpiresAt, bool ForThisAccount);

public sealed record PreviewLink(string Token) : IQuery<LinkPreview>;

internal sealed class PreviewLinkHandler(ICurrentUser current, IIdentityRepository identity, IGuardianLinkRepository links, IClock clock)
    : IQueryHandler<PreviewLink, LinkPreview>
{
    public async Task<Result<LinkPreview>> Handle(PreviewLink query, CancellationToken cancellationToken)
    {
        var link = await LinkTokens.FindPendingAsync(links, query.Token, clock.UtcNow, cancellationToken);
        var me = await identity.FindUserAsync(current.RequiredUserId, cancellationToken);
        if (link is null || me is null)
        {
            return LinkErrors.InvitationInvalid;
        }

        return new LinkPreview(
            await LinkTokens.InviterNameAsync(link, identity, links, cancellationToken),
            link.Initiator,
            link.ExpiresAt,
            EmailAddress.Normalize(link.InvitedEmail!) == me.NormalizedEmail);
    }
}

/// <summary>Accepts an invitation. A guardian accepting says how they're related and gives consent.</summary>
public sealed record AcceptLink(string Token, Relationship? Relationship, bool IsPrimaryPayer, bool Consent) : ICommand<Unit>;

internal sealed class AcceptLinkValidator : AbstractValidator<AcceptLink>
{
    public AcceptLinkValidator() =>
        RuleFor(c => c.Token).NotEmpty().WithMessage("This link is incomplete.").MaximumLength(200);
}

internal sealed class AcceptLinkHandler(
    ICurrentUser current, IIdentityRepository identity, IPeopleRepository people, IGuardianLinkRepository links, IClock clock)
    : ICommandHandler<AcceptLink, Unit>
{
    public async Task<Result<Unit>> Handle(AcceptLink command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var link = await LinkTokens.FindPendingAsync(links, command.Token, now, cancellationToken);
        var me = await identity.FindUserAsync(current.RequiredUserId, cancellationToken);
        if (link is null || me is null)
        {
            return LinkErrors.InvitationInvalid;
        }

        if (EmailAddress.Normalize(link.InvitedEmail!) != me.NormalizedEmail)
        {
            return LinkUseCaseErrors.WrongAccount;
        }

        if (link.Initiator == LinkInitiator.Guardian)
        {
            if (!current.Roles.Contains(Authorization.Roles.Learner.Key))
            {
                return LinkUseCaseErrors.WrongRole;
            }

            if (await people.FindLearnerByUserAsync(me.Id, cancellationToken) is not { } learner)
            {
                return LinkUseCaseErrors.NoLearnerProfile;
            }

            if (await links.ActiveLinkExistsAsync(learner.Id, link.GuardianUserId!.Value, cancellationToken))
            {
                return LinkUseCaseErrors.AlreadyLinked;
            }

            var accepted = link.AcceptAsLearner(learner.Id, now);
            if (accepted.IsFailure)
            {
                return accepted.Error;
            }

            if (link.IsPrimaryPayer)
            {
                await PrimaryPayer.SetAsync(links, link, true, cancellationToken);
            }

            return Unit.Value;
        }

        if (!current.Roles.Contains(Authorization.Roles.Guardian.Key))
        {
            return LinkUseCaseErrors.WrongRole;
        }

        if (await people.FindGuardianByUserAsync(me.Id, cancellationToken) is null)
        {
            return LinkUseCaseErrors.NoGuardianProfile;
        }

        if (command.Relationship is not { } relationship || !Enum.IsDefined(relationship))
        {
            return LinkUseCaseErrors.RelationshipRequired;
        }

        if (!command.Consent)
        {
            return LinkUseCaseErrors.ConsentRequired;
        }

        if (await links.ActiveLinkExistsAsync(link.LearnerId!.Value, me.Id, cancellationToken))
        {
            return LinkUseCaseErrors.AlreadyLinked;
        }

        var done = link.AcceptAsGuardian(me.Id, relationship, command.IsPrimaryPayer, now);
        if (done.IsFailure)
        {
            return done.Error;
        }

        if (command.IsPrimaryPayer)
        {
            await PrimaryPayer.SetAsync(links, link, true, cancellationToken);
        }

        return Unit.Value;
    }
}

internal static class PrimaryPayer
{
    /// <summary>At most one primary payer per learner: choosing one clears the others.</summary>
    public static async Task SetAsync(IGuardianLinkRepository links, GuardianLink link, bool value, CancellationToken cancellationToken)
    {
        if (value && link.LearnerId is { } learnerId)
        {
            foreach (var other in await links.ActiveForLearnerAsync(learnerId, cancellationToken))
            {
                if (other.Id != link.Id)
                {
                    other.SetPrimaryPayer(false);
                }
            }
        }

        link.SetPrimaryPayer(value);
    }
}

internal static class LinkTokens
{
    public static async Task<GuardianLink?> FindPendingAsync(IGuardianLinkRepository links, string? token, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200)
        {
            return null;
        }

        var link = await links.FindByTokenAsync(RefreshTokens.Hash(token), cancellationToken);
        return link is not null && link.IsPendingAt(now) ? link : null;
    }

    public static async Task<string> InviterNameAsync(GuardianLink link, IIdentityRepository identity, IGuardianLinkRepository links, CancellationToken cancellationToken)
    {
        Guid? inviterUser = link.Initiator == LinkInitiator.Guardian
            ? link.GuardianUserId
            : (await links.FindLearnerAsync(link.LearnerId!.Value, cancellationToken))?.UserId;
        return inviterUser is { } id && await identity.FindUserAsync(id, cancellationToken) is { } user ? user.DisplayName : "Someone";
    }
}

// ---------------------------------------------------------------- emails after commit

/// <summary>Issues the invitation link (only its hash is stored) and emails it.</summary>
internal sealed class SendLinkInvitation(
    IGuardianLinkRepository links,
    IIdentityRepository identity,
    IUnitOfWork unitOfWork,
    ILinkEmails emails,
    IPeopleLinks webLinks,
    IClock clock) : IDomainEventHandler<GuardianLinkInvited>
{
    private sealed record Outgoing(string Email, string Inviter, LinkInitiator Initiator, string Token, DateTimeOffset ExpiresAt);

    public async Task Handle(GuardianLinkInvited domainEvent, CancellationToken cancellationToken)
    {
        var outgoing = await unitOfWork.ExecuteInTransaction(async ct =>
        {
            var link = await links.FindAsync(domainEvent.LinkId, ct);
            if (link is null || !link.IsPendingAt(clock.UtcNow))
            {
                return Result.Success<Outgoing?>(null);
            }

            var token = RefreshTokens.Generate();
            link.UseLink(RefreshTokens.Hash(token));
            var inviter = await LinkTokens.InviterNameAsync(link, identity, links, ct);
            return Result.Success<Outgoing?>(new Outgoing(link.InvitedEmail!, inviter, link.Initiator, token, link.ExpiresAt));
        }, cancellationToken);

        if (outgoing.Value is { } o)
        {
            await emails.SendInvitationAsync(new EmailRecipient(o.Email), o.Inviter, o.Initiator, webLinks.AcceptLink(o.Token), o.ExpiresAt, cancellationToken);
        }
    }
}

/// <summary>Tells both sides when a link starts or ends, so a change nobody expected is noticed.</summary>
internal sealed class TellBothSidesAboutLinks(
    IGuardianLinkRepository links, IIdentityRepository identity, ILinkEmails emails, IPeopleLinks webLinks, INotifier notifier,
    IPlatformConfiguration platform)
    : IDomainEventHandler<GuardianLinkAccepted>, IDomainEventHandler<GuardianLinkEnded>
{
    public async Task Handle(GuardianLinkAccepted domainEvent, CancellationToken cancellationToken)
    {
        var (learner, guardian) = await PeopleAsync(domainEvent.LearnerId, domainEvent.GuardianUserId, cancellationToken);
        if (learner is null || guardian is null)
        {
            return;
        }

        await TellAsync(domainEvent, "family.link_started", guardian, LinkInitiator.Guardian, NoticeTemplates.LinkStartedForGuardian, learner, cancellationToken);
        await TellAsync(domainEvent, "family.link_started", learner, LinkInitiator.Learner, NoticeTemplates.LinkStartedForLearner, guardian, cancellationToken);
    }

    public async Task Handle(GuardianLinkEnded domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.LearnerId is not { } learnerId || domainEvent.GuardianUserId is not { } guardianId)
        {
            return; // A withdrawn invitation: nobody else was involved yet.
        }

        var link = await links.FindAsync(domainEvent.LinkId, cancellationToken);
        if (link?.AcceptedAt is null)
        {
            return;
        }

        var (learner, guardian) = await PeopleAsync(learnerId, guardianId, cancellationToken);
        if (learner is null || guardian is null)
        {
            return;
        }

        await TellAsync(domainEvent, "family.link_ended", guardian, LinkInitiator.Guardian, NoticeTemplates.LinkEndedForGuardian, learner, cancellationToken);
        await TellAsync(domainEvent, "family.link_ended", learner, LinkInitiator.Learner, NoticeTemplates.LinkEndedForLearner, guardian, cancellationToken);
    }

    private async Task TellAsync(
        IDomainEvent cause, string eventName, Domain.Identity.User to, LinkInitiator side, NoticeTemplate template, Domain.Identity.User other, CancellationToken cancellationToken)
    {
        var page = webLinks.ManageLinks(side);
        var text = (await platform.WordingsAsync(cancellationToken)).Of(template, ("person", other.DisplayName));
        await notifier.TellAsync(
            cause, eventName, to.Id, NotificationTopic.Family, text.Title, text.Message, page.AbsolutePath,
            ct => emails.SendNoticeAsync(new EmailRecipient(to.Email, to.DisplayName), text.Title, text.Email, page, ct),
            cancellationToken);
    }

    private async Task<(Domain.Identity.User? Learner, Domain.Identity.User? Guardian)> PeopleAsync(Guid learnerId, Guid guardianUserId, CancellationToken cancellationToken)
    {
        var profile = await links.FindLearnerAsync(learnerId, cancellationToken);
        var learner = profile is null ? null : await identity.FindUserAsync(profile.UserId, cancellationToken);
        return (learner, await identity.FindUserAsync(guardianUserId, cancellationToken));
    }
}
