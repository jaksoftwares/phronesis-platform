using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;
using EmailAddress = Phronesis.Domain.Identity.EmailAddress;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Application.Identity;

// ---------------------------------------------------------------- profile

/// <summary>The signed-in person changes the name shown on their account.</summary>
public sealed record UpdateProfile(string DisplayName) : ICommand<CurrentUserResponse>;

internal sealed class UpdateProfileValidator : AbstractValidator<UpdateProfile>
{
    public UpdateProfileValidator() =>
        RuleFor(c => c.DisplayName).Must(n => !string.IsNullOrWhiteSpace(n)).WithMessage("Enter your name.")
            .MaximumLength(User.MaxDisplayNameLength).WithMessage($"Keep your name to {User.MaxDisplayNameLength} characters.");
}

internal sealed class UpdateProfileHandler(ICurrentUser current, IIdentityRepository identity)
    : ICommandHandler<UpdateProfile, CurrentUserResponse>
{
    public async Task<Result<CurrentUserResponse>> Handle(UpdateProfile command, CancellationToken cancellationToken)
    {
        var user = await identity.FindUserAsync(current.RequiredUserId, cancellationToken);
        if (user is not { CanSignIn: true })
        {
            return AuthErrors.SessionEnded;
        }

        var renamed = user.Rename(command.DisplayName);
        return renamed.IsFailure ? renamed.Error : new CurrentUserResponse(user.Id, user.DisplayName, user.Email);
    }
}

// ---------------------------------------------------------------- email address

public static class EmailChangeErrors
{
    /// <summary>Only reachable by someone who has both the link and a session, so naming the reason is safe.</summary>
    public static readonly Error AddressTaken = Error.Conflict(
        "identity.email_in_use",
        "That email address now belongs to another Phronesis account, so we can't move this account to it.");
}

/// <param name="SentTo">Where the confirmation link went; null when refused.</param>
/// <param name="Refusal">A wrong current password still commits its failure count, so it is returned here rather than as a failure.</param>
public sealed record EmailChangeOutcome(string? SentTo, Error? Refusal);

/// <summary>
/// Emails a confirmation link to a new address. The account keeps its current address until the link is used.
/// Same answer whether or not the new address already belongs to another account (that holder is told instead).
/// </summary>
public sealed record RequestEmailChange(string NewEmail, string CurrentPassword) : ICommand<EmailChangeOutcome>;

internal sealed class RequestEmailChangeValidator : AbstractValidator<RequestEmailChange>
{
    public RequestEmailChangeValidator()
    {
        RuleFor(c => c.NewEmail).NotEmpty().WithMessage("Enter your new email address.")
            .Must(e => EmailAddress.Create(e).IsSuccess).WithMessage("Enter a valid email address.");
        RuleFor(c => c.CurrentPassword).NotEmpty().WithMessage("Enter your current password.").MaximumLength(1024);
    }
}

internal sealed class RequestEmailChangeHandler(
    ICurrentUser current,
    IIdentityRepository identity,
    IVerificationTokenRepository tokens,
    IPasswordHasher hasher,
    IRequestContext request,
    IClock clock) : ICommandHandler<RequestEmailChange, EmailChangeOutcome>
{
    public async Task<Result<EmailChangeOutcome>> Handle(RequestEmailChange command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var user = await identity.FindUserAsync(current.RequiredUserId, cancellationToken);
        var credential = user is null ? null : await identity.FindPasswordAsync(user.Id, cancellationToken);
        if (user is not { CanSignIn: true } || credential is null)
        {
            return new EmailChangeOutcome(null, AuthErrors.SessionEnded);
        }

        if (credential.IsLocked(now))
        {
            return new EmailChangeOutcome(null, AuthErrors.AccountLocked);
        }

        if (hasher.Verify(credential.Hash, command.CurrentPassword) == PasswordCheck.Failed)
        {
            // Counts like a failed sign-in, so this form can't be used to guess the password.
            var lockedNow = credential.RecordFailure(now);
            identity.Add(SecurityEvent.Create(
                lockedNow ? SecurityEventTypes.AccountLocked : SecurityEventTypes.EmailChangeFailed, user.Id, now, request.IpAddress, request.UserAgent, current.SessionId));
            return new EmailChangeOutcome(null, lockedNow ? AuthErrors.AccountLocked : PasswordErrors.WrongCurrentPassword);
        }

        var address = EmailAddress.Create(command.NewEmail).Value;

        // Asking again for the same address within a minute doesn't send another email (stops inbox flooding).
        var pending = await tokens.UsableForAsync(user.Id, TokenPurpose.EmailChange, now, cancellationToken);
        if (pending.Any(t => now - t.IssuedAt < VerificationPolicy.ResendInterval && EmailAddress.Normalize(t.Email!) == address.Normalized))
        {
            return new EmailChangeOutcome(address.Value, null);
        }

        var requested = user.RequestEmailChange(address, now);
        if (requested.IsFailure)
        {
            return requested.Error;
        }

        identity.Add(SecurityEvent.Create(SecurityEventTypes.EmailChangeRequested, user.Id, now, request.IpAddress, request.UserAgent, current.SessionId));
        return new EmailChangeOutcome(address.Value, null);
    }
}

/// <summary>
/// After commit: emails the confirmation link to the new address, withdrawing older ones. If the address has
/// meanwhile turned out to belong to another account, its holder is told instead and no link is made.
/// </summary>
internal sealed class SendEmailChangeLink(
    IIdentityRepository identity,
    IVerificationTokenRepository tokens,
    IUnitOfWork unitOfWork,
    IIdentityEmails emails,
    IWebLinks links,
    IClock clock) : IDomainEventHandler<EmailChangeRequested>
{
    private sealed record Outcome(EmailRecipient To, string? Token, DateTimeOffset ExpiresAt);

    public async Task Handle(EmailChangeRequested domainEvent, CancellationToken cancellationToken)
    {
        var outcome = await unitOfWork.ExecuteInTransaction(async ct =>
        {
            var user = await identity.FindUserAsync(domainEvent.UserId, ct);
            if (user is not { CanSignIn: true })
            {
                return Result.Success<Outcome?>(null);
            }

            var address = EmailAddress.Create(domainEvent.NewEmail).Value;
            if (await identity.FindUserByEmailAsync(address.Normalized, ct) is { } holder && holder.Id != user.Id)
            {
                return Result.Success<Outcome?>(new Outcome(new EmailRecipient(holder.Email, holder.DisplayName), null, default));
            }

            var now = clock.UtcNow;
            foreach (var old in await tokens.UsableForAsync(user.Id, TokenPurpose.EmailChange, now, ct))
            {
                old.Consume(now);
            }

            var token = RefreshTokens.Generate();
            var record = VerificationToken.Issue(
                user.Id, TokenPurpose.EmailChange, RefreshTokens.Hash(token), now, VerificationPolicy.EmailChangeLifetime, address.Value);
            tokens.Add(record);
            return Result.Success<Outcome?>(new Outcome(new EmailRecipient(address.Value, user.DisplayName), token, record.ExpiresAt));
        }, cancellationToken);

        switch (outcome.Value)
        {
            case { Token: { } token } o:
                await emails.SendEmailChangeConfirmationAsync(o.To, links.ConfirmEmailChange(token), o.ExpiresAt, cancellationToken);
                break;
            case { } o:
                await emails.SendEmailInUseAsync(o.To, links.SignIn(), cancellationToken);
                break;
        }
    }
}

/// <summary>Switches the account to the new address, from the link emailed to it. Works signed in or not.</summary>
public sealed record ConfirmEmailChange(string Token) : ICommand<EmailChangeConfirmed>;

public sealed record EmailChangeConfirmed(string Email);

internal sealed class ConfirmEmailChangeHandler(
    IVerificationTokenRepository tokens,
    IIdentityRepository identity,
    IRequestContext request,
    IClock clock) : ICommandHandler<ConfirmEmailChange, EmailChangeConfirmed>
{
    public async Task<Result<EmailChangeConfirmed>> Handle(ConfirmEmailChange command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var found = await EmailChangeLinks.FindAsync(tokens, identity, command.Token, TokenPurpose.EmailChange, now, cancellationToken);
        if (found is not var (_, user, address))
        {
            return VerificationErrors.LinkInvalid;
        }

        if (await identity.FindUserByEmailAsync(address.Normalized, cancellationToken) is { } holder && holder.Id != user.Id)
        {
            return EmailChangeErrors.AddressTaken;
        }

        // Every outstanding change link ends here, this one included.
        foreach (var pending in await tokens.UsableForAsync(user.Id, TokenPurpose.EmailChange, now, cancellationToken))
        {
            pending.Consume(now);
        }

        if (user.ChangeEmail(address, now).IsFailure)
        {
            return VerificationErrors.LinkInvalid;
        }

        identity.Add(SecurityEvent.Create(SecurityEventTypes.EmailChanged, user.Id, now, request.IpAddress, request.UserAgent));
        return new EmailChangeConfirmed(user.Email);
    }
}

/// <summary>
/// After commit: tells the previous address its account moved, with a seven-day link to undo it. Undoing is
/// the way back for someone whose account was taken over, since password resets now go to the new address.
/// </summary>
internal sealed class OfferUndoOfEmailChange(
    IIdentityRepository identity,
    IVerificationTokenRepository tokens,
    IUnitOfWork unitOfWork,
    IIdentityEmails emails,
    IWebLinks links,
    IClock clock) : IDomainEventHandler<EmailChanged>
{
    public async Task Handle(EmailChanged domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.Undone)
        {
            return;
        }

        var issued = await unitOfWork.ExecuteInTransaction(async ct =>
        {
            var user = await identity.FindUserAsync(domainEvent.UserId, ct);
            if (user is null)
            {
                return Result.Success<(User, string, DateTimeOffset)?>(null);
            }

            var now = clock.UtcNow;
            var token = RefreshTokens.Generate();
            var record = VerificationToken.Issue(
                user.Id, TokenPurpose.EmailChangeUndo, RefreshTokens.Hash(token), now, VerificationPolicy.EmailChangeUndoLifetime, domainEvent.PreviousEmail);
            tokens.Add(record);
            return Result.Success<(User, string, DateTimeOffset)?>((user, token, record.ExpiresAt));
        }, cancellationToken);

        if (issued.Value is var (user, plaintext, expiresAt))
        {
            await emails.SendEmailChangedAsync(
                new EmailRecipient(domainEvent.PreviousEmail, user.DisplayName), domainEvent.NewEmail, domainEvent.At, links.UndoEmailChange(plaintext), expiresAt, cancellationToken);
        }
    }
}

/// <summary>
/// From the link sent to the previous address: moves the account back, signs out every session, withdraws
/// pending change links and emails a password-reset link, since whoever made the change knew the password.
/// </summary>
public sealed record UndoEmailChange(string Token) : ICommand<EmailChangeConfirmed>;

internal sealed class UndoEmailChangeHandler(
    IVerificationTokenRepository tokens,
    IIdentityRepository identity,
    ISessionRevoker sessions,
    IRequestContext request,
    IClock clock) : ICommandHandler<UndoEmailChange, EmailChangeConfirmed>
{
    public async Task<Result<EmailChangeConfirmed>> Handle(UndoEmailChange command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var found = await EmailChangeLinks.FindAsync(tokens, identity, command.Token, TokenPurpose.EmailChangeUndo, now, cancellationToken);
        if (found is not var (token, user, address))
        {
            return VerificationErrors.LinkInvalid;
        }

        if (await identity.FindUserByEmailAsync(address.Normalized, cancellationToken) is { } holder && holder.Id != user.Id)
        {
            return EmailChangeErrors.AddressTaken;
        }

        token.Consume(now);
        foreach (var pending in await tokens.UsableForAsync(user.Id, TokenPurpose.EmailChange, now, cancellationToken))
        {
            pending.Consume(now);
        }

        if (user.NormalizedEmail != address.Normalized)
        {
            user.ChangeEmail(address, now, undo: true);
        }

        await sessions.EndAllAsync(user.Id, SessionEndReason.EmailChangeUndone, cancellationToken);
        user.RequestPasswordReset(now);
        identity.Add(SecurityEvent.Create(SecurityEventTypes.EmailChangeUndone, user.Id, now, request.IpAddress, request.UserAgent));
        return new EmailChangeConfirmed(user.Email);
    }
}

internal static class EmailChangeLinks
{
    /// <summary>The usable link, its active account and the address it carries; null for anything else.</summary>
    public static async Task<(VerificationToken Token, User User, EmailAddress Address)?> FindAsync(
        IVerificationTokenRepository tokens, IIdentityRepository identity, string? plaintext, TokenPurpose purpose, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(plaintext) || plaintext.Length > 200)
        {
            return null;
        }

        var token = await tokens.FindAsync(RefreshTokens.Hash(plaintext), purpose, cancellationToken);
        if (token is null || !token.IsUsable(now) || token.Email is null)
        {
            return null;
        }

        var user = await identity.FindUserAsync(token.UserId, cancellationToken);
        var address = EmailAddress.Create(token.Email);
        return user is { CanSignIn: true } && address.IsSuccess ? (token, user, address.Value) : null;
    }
}

// ---------------------------------------------------------------- devices (sessions)

/// <param name="Device">A readable description such as "Chrome on Windows".</param>
/// <param name="Current">The session making this request.</param>
public sealed record MySession(
    Guid Id, string Device, string? IpAddress, DateTimeOffset StartedAt, DateTimeOffset LastActiveAt, bool Current, bool TwoStepVerified);

/// <summary>Where the signed-in person is signed in: active sessions, this one first, then most recently used.</summary>
public sealed record ListMySessions : IQuery<IReadOnlyList<MySession>>;

internal sealed class ListMySessionsHandler(ICurrentUser current, IIdentityRepository identity, IClock clock)
    : IQueryHandler<ListMySessions, IReadOnlyList<MySession>>
{
    public async Task<Result<IReadOnlyList<MySession>>> Handle(ListMySessions query, CancellationToken cancellationToken)
    {
        var sessions = await identity.ActiveSessionsForAsync(current.RequiredUserId, clock.UtcNow, cancellationToken);
        IReadOnlyList<MySession> result = sessions
            .Select(s => new MySession(s.Id, DeviceNames.Describe(s.UserAgent), s.IpAddress, s.StartedAt, s.LastUsedAt, s.Id == current.SessionId, s.MfaVerified))
            .OrderByDescending(s => s.Current).ThenByDescending(s => s.LastActiveAt)
            .ToList();
        return Result.Success(result);
    }
}

public static class SessionErrors
{
    public static readonly Error NotFound = Error.NotFound("identity.session_not_found", "That device is already signed out.");

    public static readonly Error IsCurrent = Error.Conflict("identity.session_is_current", "To sign out of this device, use Sign out.");
}

/// <summary>Signs one of the person's other devices out.</summary>
public sealed record EndMySession(Guid SessionId) : ICommand<Unit>;

internal sealed class EndMySessionHandler(
    ICurrentUser current, IIdentityRepository identity, ISessionStatusCache cache, IRequestContext request, IClock clock)
    : ICommandHandler<EndMySession, Unit>
{
    public async Task<Result<Unit>> Handle(EndMySession command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var session = await identity.FindSessionAsync(command.SessionId, cancellationToken);

        // Someone else's session answers the same as an ended one.
        if (session is null || session.UserId != current.RequiredUserId || !session.IsActive(now))
        {
            return SessionErrors.NotFound;
        }

        if (session.Id == current.SessionId)
        {
            return SessionErrors.IsCurrent;
        }

        session.End(SessionEndReason.RevokedByUser, now);
        cache.Forget(session.Id);
        identity.Add(SecurityEvent.Create(
            SecurityEventTypes.SessionRevoked, session.UserId, now, request.IpAddress, request.UserAgent, current.SessionId, detail: session.Id.ToString()));
        return Unit.Value;
    }
}

public sealed record EndedSessionsResponse(int Ended);

/// <summary>Signs out every device except this one.</summary>
public sealed record EndMyOtherSessions : ICommand<EndedSessionsResponse>;

internal sealed class EndMyOtherSessionsHandler(ICurrentUser current, ISessionRevoker sessions)
    : ICommandHandler<EndMyOtherSessions, EndedSessionsResponse>
{
    public async Task<Result<EndedSessionsResponse>> Handle(EndMyOtherSessions command, CancellationToken cancellationToken) =>
        new EndedSessionsResponse(
            await sessions.EndAllAsync(current.RequiredUserId, SessionEndReason.RevokedByUser, cancellationToken, keep: current.SessionId));
}
