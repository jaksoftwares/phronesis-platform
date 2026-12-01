using Phronesis.Domain.Common;

namespace Phronesis.Domain.People;

public enum Relationship
{
    Mother,
    Father,
    Guardian,
    Grandparent,
    OtherRelative,
}

/// <summary>Who started the link, and so who has to accept it.</summary>
public enum LinkInitiator
{
    /// <summary>A guardian invited a learner; the learner accepts.</summary>
    Guardian,

    /// <summary>A learner invited a guardian; the guardian accepts (and gives consent).</summary>
    Learner,
}

public enum LinkStatus
{
    Invited,
    Active,

    /// <summary>Ended by either side, withdrawn before acceptance, or expired.</summary>
    Ended,
}

/// <summary>What a linked guardian may see about the learner (D-020: progress, attendance and payments).</summary>
public sealed record GuardianVisibility(bool Progress, bool Attendance, bool Payments)
{
    public static readonly GuardianVisibility Everything = new(true, true, true);
}

/// <summary>
/// A guardian linked to a learner. Starts as an invitation to an email address (only the link's SHA-256
/// hash is stored, seven days); the invited side is filled in when someone signed in with that address
/// accepts, so the inviter never learns whether the address has an account. The guardian's consent is recorded on
/// the link, with the version of the consent statement they agreed to; a learner under 18 needs an
/// active, consenting link before buying anything or joining live classes (D-020).
/// </summary>
public sealed class GuardianLink : AggregateRoot
{
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(7);

    /// <summary>Bump when the consent wording changes; each link keeps the version agreed to.</summary>
    public const int CurrentConsentVersion = 1;

    private GuardianLink()
    {
    }

    /// <summary>The canonical learner ID; null while a guardian's invitation to a learner is open.</summary>
    public Guid? LearnerId { get; private set; }

    /// <summary>The guardian's account; null while a learner's invitation to a guardian is open.</summary>
    public Guid? GuardianUserId { get; private set; }

    public LinkInitiator Initiator { get; private set; }

    public LinkStatus Status { get; private set; }

    /// <summary>Set by the guardian; null until a guardian has said how they're related.</summary>
    public Relationship? Relationship { get; private set; }

    /// <summary>The guardian who usually pays for this learner. At most one per learner.</summary>
    public bool IsPrimaryPayer { get; private set; }

    public bool CanSeeProgress { get; private set; } = true;

    public bool CanSeeAttendance { get; private set; } = true;

    public bool CanSeePayments { get; private set; } = true;

    public DateTimeOffset? ConsentGivenAt { get; private set; }

    public int? ConsentVersion { get; private set; }

    /// <summary>Address the invitation went to; cleared once accepted.</summary>
    public string? InvitedEmail { get; private set; }

    public string? TokenHash { get; private set; }

    public DateTimeOffset InvitedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset? AcceptedAt { get; private set; }

    public DateTimeOffset? EndedAt { get; private set; }

    public Guid? EndedBy { get; private set; }

    public bool HasConsent => ConsentGivenAt is not null;

    public bool IsActive => Status == LinkStatus.Active;

    public GuardianVisibility Visibility => new(CanSeeProgress, CanSeeAttendance, CanSeePayments);

    public bool IsPendingAt(DateTimeOffset at) => Status == LinkStatus.Invited && at < ExpiresAt;

    /// <summary>A guardian invites a learner, giving consent and their relationship now.</summary>
    public static GuardianLink InviteLearner(
        Guid guardianUserId, string learnerEmail, Relationship relationship, bool isPrimaryPayer, DateTimeOffset at)
    {
        var link = Invite(null, guardianUserId, LinkInitiator.Guardian, learnerEmail, at);
        link.Relationship = relationship;
        link.IsPrimaryPayer = isPrimaryPayer;
        link.ConsentGivenAt = at;
        link.ConsentVersion = CurrentConsentVersion;
        return link;
    }

    /// <summary>A learner invites a guardian; the guardian gives consent when accepting.</summary>
    public static GuardianLink InviteGuardian(Guid learnerId, string guardianEmail, DateTimeOffset at) =>
        Invite(learnerId, null, LinkInitiator.Learner, guardianEmail, at);

    private static GuardianLink Invite(Guid? learnerId, Guid? guardianUserId, LinkInitiator initiator, string email, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        var link = new GuardianLink
        {
            LearnerId = learnerId,
            GuardianUserId = guardianUserId,
            Initiator = initiator,
            Status = LinkStatus.Invited,
            InvitedEmail = email,
            InvitedAt = at,
            ExpiresAt = at + InvitationLifetime,
        };
        link.Raise(new GuardianLinkInvited(link.Id, initiator, at));
        return link;
    }

    /// <summary>Called when the invitation email goes out; only the link's hash is kept.</summary>
    public void UseLink(string tokenHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tokenHash);
        TokenHash = tokenHash;
    }

    /// <summary>The invited learner accepts a guardian's invitation.</summary>
    public Result AcceptAsLearner(Guid learnerId, DateTimeOffset at)
    {
        if (Initiator != LinkInitiator.Guardian || !IsPendingAt(at))
        {
            return Result.Failure(LinkErrors.InvitationInvalid);
        }

        LearnerId = learnerId;
        Activate(at);
        return Result.Success();
    }

    /// <summary>The guardian accepts a learner's invitation, saying how they're related and giving consent.</summary>
    public Result AcceptAsGuardian(Guid guardianUserId, Relationship relationship, bool isPrimaryPayer, DateTimeOffset at)
    {
        if (Initiator != LinkInitiator.Learner || !IsPendingAt(at))
        {
            return Result.Failure(LinkErrors.InvitationInvalid);
        }

        GuardianUserId = guardianUserId;
        Relationship = relationship;
        IsPrimaryPayer = isPrimaryPayer;
        ConsentGivenAt = at;
        ConsentVersion = CurrentConsentVersion;
        Activate(at);
        return Result.Success();
    }

    public void SetPrimaryPayer(bool value) => IsPrimaryPayer = value;

    public void ChangeRelationship(Relationship relationship) => Relationship = relationship;

    /// <summary>An adult learner chooses what this guardian sees. Learners under 18 can't narrow it (D-020).</summary>
    public Result ChangeVisibility(GuardianVisibility visibility, bool learnerIsMinor)
    {
        ArgumentNullException.ThrowIfNull(visibility);
        if (learnerIsMinor)
        {
            return Result.Failure(LinkErrors.MinorCannotNarrowVisibility);
        }

        CanSeeProgress = visibility.Progress;
        CanSeeAttendance = visibility.Attendance;
        CanSeePayments = visibility.Payments;
        return Result.Success();
    }

    /// <summary>Ends an active link or withdraws an invitation. Returns false when it had already ended.</summary>
    public bool End(Guid by, DateTimeOffset at)
    {
        if (Status == LinkStatus.Ended)
        {
            return false;
        }

        Status = LinkStatus.Ended;
        EndedAt = at;
        EndedBy = by;
        TokenHash = null;
        IsPrimaryPayer = false;
        Raise(new GuardianLinkEnded(Id, LearnerId, GuardianUserId, by, at));
        return true;
    }

    private void Activate(DateTimeOffset at)
    {
        Status = LinkStatus.Active;
        AcceptedAt = at;
        TokenHash = null;
        InvitedEmail = null;
        Raise(new GuardianLinkAccepted(Id, LearnerId!.Value, GuardianUserId!.Value, at));
    }
}

public sealed record GuardianLinkInvited(Guid LinkId, LinkInitiator Initiator, DateTimeOffset At) : DomainEvent(At);

public sealed record GuardianLinkAccepted(Guid LinkId, Guid LearnerId, Guid GuardianUserId, DateTimeOffset At) : DomainEvent(At);

public sealed record GuardianLinkEnded(Guid LinkId, Guid? LearnerId, Guid? GuardianUserId, Guid EndedBy, DateTimeOffset At) : DomainEvent(At);

public static class LinkErrors
{
    public static readonly Error InvitationInvalid = Error.Failure(
        "people.link_invitation_invalid",
        "This invitation has expired, been withdrawn or already been used. Ask for a new one.");

    public static readonly Error MinorCannotNarrowVisibility = Error.Forbidden(
        "people.minor_visibility_fixed",
        "While you're under 18, your linked parents and guardians can see your progress, attendance and payments.");
}
