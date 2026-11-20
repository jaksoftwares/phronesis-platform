using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;
using EmailAddress = Phronesis.Domain.Identity.EmailAddress;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Application.Identity;

/// <summary>Emails a reset link. Always succeeds, so it reveals nothing about whether the address has an account.</summary>
public sealed record RequestPasswordReset(string Email) : ICommand<Unit>;

internal sealed class RequestPasswordResetHandler(
    IIdentityRepository identity,
    IVerificationTokenRepository tokens,
    IRequestContext request,
    IClock clock) : ICommandHandler<RequestPasswordReset, Unit>
{
    public async Task<Result<Unit>> Handle(RequestPasswordReset command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var user = await identity.FindUserByEmailAsync(EmailAddress.Normalize(command.Email ?? string.Empty), cancellationToken);
        if (user is null)
        {
            return Unit.Value;
        }

        // An unconfirmed account can't reset yet; the confirmation link is what it needs.
        var purpose = user.Status == AccountStatus.PendingVerification ? TokenPurpose.EmailVerification : TokenPurpose.PasswordReset;
        var last = await tokens.LastIssuedAtAsync(user.Id, purpose, cancellationToken);
        if (last is not null && now - last < VerificationPolicy.ResendInterval)
        {
            return Unit.Value;
        }

        if (purpose == TokenPurpose.EmailVerification)
        {
            user.RequestVerificationEmail(now);
        }
        else if (user.RequestPasswordReset(now))
        {
            identity.Add(SecurityEvent.Create(SecurityEventTypes.PasswordResetRequested, user.Id, now, request.IpAddress, request.UserAgent));
        }

        return Unit.Value;
    }
}

/// <summary>After commit: issues a one-hour reset link (withdrawing older ones) and emails it.</summary>
internal sealed class SendPasswordResetEmail(
    IIdentityRepository identity,
    IVerificationTokenRepository tokens,
    IUnitOfWork unitOfWork,
    IIdentityEmails emails,
    IWebLinks links,
    IClock clock) : IDomainEventHandler<PasswordResetRequested>
{
    public async Task Handle(PasswordResetRequested domainEvent, CancellationToken cancellationToken)
    {
        var issued = await unitOfWork.ExecuteInTransaction(async ct =>
        {
            var user = await identity.FindUserAsync(domainEvent.UserId, ct);
            if (user is not { CanSignIn: true })
            {
                return Result.Success<(User, string, DateTimeOffset)?>(null);
            }

            var now = clock.UtcNow;
            foreach (var old in await tokens.UsableForAsync(user.Id, TokenPurpose.PasswordReset, now, ct))
            {
                old.Consume(now);
            }

            var token = RefreshTokens.Generate();
            var record = VerificationToken.Issue(user.Id, TokenPurpose.PasswordReset, RefreshTokens.Hash(token), now, VerificationPolicy.PasswordResetLifetime);
            tokens.Add(record);
            return Result.Success<(User, string, DateTimeOffset)?>((user, token, record.ExpiresAt));
        }, cancellationToken);

        if (issued.Value is var (user, plaintext, expiresAt))
        {
            await emails.SendPasswordResetAsync(new EmailRecipient(user.Email, user.DisplayName), links.ResetPassword(plaintext), expiresAt, cancellationToken);
        }
    }
}

/// <summary>Sets a new password from an emailed link, then signs the account out everywhere.</summary>
public sealed record ResetPassword(string Token, string Password) : ICommand<Unit>;

internal sealed class ResetPasswordHandler(
    IVerificationTokenRepository tokens,
    IIdentityRepository identity,
    IPasswordHasher hasher,
    PasswordPolicy policy,
    ISessionRevoker sessions,
    IRequestContext request,
    IClock clock) : ICommandHandler<ResetPassword, Unit>
{
    public async Task<Result<Unit>> Handle(ResetPassword command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(command.Token) || command.Token.Length > 200)
        {
            return VerificationErrors.LinkInvalid;
        }

        var now = clock.UtcNow;
        var token = await tokens.FindAsync(RefreshTokens.Hash(command.Token), TokenPurpose.PasswordReset, cancellationToken);
        var user = token is { } t && t.IsUsable(now) ? await identity.FindUserAsync(t.UserId, cancellationToken) : null;
        if (token is null || user is not { CanSignIn: true })
        {
            return VerificationErrors.LinkInvalid;
        }

        // A rejected password leaves the link usable (the whole command rolls back), so the person can try again.
        if (await policy.CheckAsync(command.Password, "password", user.Email, user.DisplayName, cancellationToken) is { } weak)
        {
            return weak;
        }

        token.Consume(now);
        var hash = hasher.Hash(command.Password);
        if (await identity.FindPasswordAsync(user.Id, cancellationToken) is { } credential)
        {
            credential.Replace(hash, viaReset: true, now);
        }
        else
        {
            var created = PasswordCredential.Create(user.Id, hash, now);
            created.Replace(hash, viaReset: true, now);
            identity.Add(created);
        }

        // Whoever might have known the old password is signed out everywhere.
        await sessions.EndAllAsync(user.Id, SessionEndReason.PasswordChanged, cancellationToken);
        identity.Add(SecurityEvent.Create(SecurityEventTypes.PasswordReset, user.Id, now, request.IpAddress, request.UserAgent));
        return Unit.Value;
    }
}

/// <summary>Whether the change went through. Like sign-in, a wrong current password still commits its failure count.</summary>
public sealed record PasswordChangeOutcome(Error? Refusal);

/// <summary>Changes the signed-in person's password; their other sessions are signed out.</summary>
public sealed record ChangePassword(string CurrentPassword, string NewPassword) : ICommand<PasswordChangeOutcome>;

internal sealed class ChangePasswordValidator : AbstractValidator<ChangePassword>
{
    public ChangePasswordValidator()
    {
        RuleFor(c => c.CurrentPassword).NotEmpty().WithMessage("Enter your current password.").MaximumLength(1024);
        RuleFor(c => c.NewPassword).NotEmpty().WithMessage("Enter a new password.").MaximumLength(1024);
    }
}

public static class PasswordErrors
{
    public static readonly Error WrongCurrentPassword = new ValidationError(new Dictionary<string, string[]>
    {
        ["currentPassword"] = ["Your current password is incorrect."],
    });

    public static readonly Error SameAsCurrent = new ValidationError(new Dictionary<string, string[]>
    {
        ["newPassword"] = ["Choose a password different from your current one."],
    });
}

internal sealed class ChangePasswordHandler(
    ICurrentUser current,
    IIdentityRepository identity,
    IPasswordHasher hasher,
    PasswordPolicy policy,
    ISessionRevoker sessions,
    IRequestContext request,
    IClock clock) : ICommandHandler<ChangePassword, PasswordChangeOutcome>
{
    public async Task<Result<PasswordChangeOutcome>> Handle(ChangePassword command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var user = await identity.FindUserAsync(current.RequiredUserId, cancellationToken);
        var credential = user is null ? null : await identity.FindPasswordAsync(user.Id, cancellationToken);
        if (user is not { CanSignIn: true } || credential is null)
        {
            return new PasswordChangeOutcome(AuthErrors.SessionEnded);
        }

        if (credential.IsLocked(now))
        {
            return new PasswordChangeOutcome(AuthErrors.AccountLocked);
        }

        if (hasher.Verify(credential.Hash, command.CurrentPassword) == PasswordCheck.Failed)
        {
            // Counts like a failed sign-in, so this form can't be used to guess the password.
            var lockedNow = credential.RecordFailure(now);
            identity.Add(SecurityEvent.Create(
                lockedNow ? SecurityEventTypes.AccountLocked : SecurityEventTypes.PasswordChangeFailed, user.Id, now, request.IpAddress, request.UserAgent, current.SessionId));
            return new PasswordChangeOutcome(lockedNow ? AuthErrors.AccountLocked : PasswordErrors.WrongCurrentPassword);
        }

        if (command.NewPassword == command.CurrentPassword)
        {
            return PasswordErrors.SameAsCurrent;
        }

        if (await policy.CheckAsync(command.NewPassword, "newPassword", user.Email, user.DisplayName, cancellationToken) is { } weak)
        {
            return weak;
        }

        credential.Replace(hasher.Hash(command.NewPassword), viaReset: false, now);
        await sessions.EndAllAsync(user.Id, SessionEndReason.PasswordChanged, cancellationToken, keep: current.SessionId);
        identity.Add(SecurityEvent.Create(SecurityEventTypes.PasswordChanged, user.Id, now, request.IpAddress, request.UserAgent, current.SessionId));
        return new PasswordChangeOutcome(null);
    }
}

/// <summary>Tells the account holder their password changed, with a way back in if it wasn't them.</summary>
internal sealed class TellAccountHolderPasswordChanged(IIdentityRepository identity, IIdentityEmails emails, IWebLinks links)
    : IDomainEventHandler<PasswordChanged>
{
    public async Task Handle(PasswordChanged domainEvent, CancellationToken cancellationToken)
    {
        if (await identity.FindUserAsync(domainEvent.UserId, cancellationToken) is { } user)
        {
            await emails.SendPasswordChangedAsync(new EmailRecipient(user.Email, user.DisplayName), domainEvent.At, links.ForgotPassword(), cancellationToken);
        }
    }
}
