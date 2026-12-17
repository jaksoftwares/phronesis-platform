using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;
using EmailAddress = Phronesis.Domain.Identity.EmailAddress;

namespace Phronesis.Application.Identity;

/// <summary>Tokens for a session. The refresh token goes only into an HttpOnly cookie, never a response body.</summary>
public sealed record IssuedSession(string AccessToken, DateTimeOffset AccessTokenExpiresAt, string RefreshToken, DateTimeOffset RefreshTokenExpiresAt);

/// <summary>
/// Sign-in and refresh always <i>succeed</i> as commands, so the failure counter, lockout, session revocation
/// and security events they record are committed. Whether the person got in is <see cref="Refusal"/>.
/// </summary>
public sealed record AuthOutcome(IssuedSession? Session, Error? Refusal, IssuedMfaChallenge? Challenge = null)
{
    public static AuthOutcome Granted(IssuedSession session) => new(session, null);

    public static AuthOutcome Refused(Error refusal) => new(null, refusal);

    /// <summary>The password was right; a second step (code, or set-up for staff) comes next.</summary>
    public static AuthOutcome SecondStep(IssuedMfaChallenge challenge) => new(null, null, challenge);
}

/// <summary>The challenge token goes to the browser once; only its hash is stored.</summary>
public sealed record IssuedMfaChallenge(string Token, MfaChallengePurpose Purpose, DateTimeOffset ExpiresAt);

public sealed record SignIn(string Email, string Password) : ICommand<AuthOutcome>;

internal sealed class SignInValidator : AbstractValidator<SignIn>
{
    public SignInValidator()
    {
        RuleFor(c => c.Email).NotEmpty().WithMessage("Enter your email address.").MaximumLength(EmailAddress.MaxLength);
        // Generous upper bound: refuse megabyte "passwords" before they reach the slow hasher.
        RuleFor(c => c.Password).NotEmpty().WithMessage("Enter your password.").MaximumLength(1024);
    }
}

internal sealed class SignInHandler(
    IIdentityRepository identity,
    IPasswordHasher hasher,
    SessionIssuer issuer,
    IMfaRepository mfa,
    IRequestContext request,
    IClock clock) : ICommandHandler<SignIn, AuthOutcome>
{
    public async Task<Result<AuthOutcome>> Handle(SignIn command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var user = await identity.FindUserByEmailAsync(EmailAddress.Normalize(command.Email), cancellationToken);
        var credential = user is null ? null : await identity.FindPasswordAsync(user.Id, cancellationToken);

        if (user is null || credential is null)
        {
            hasher.VerifyAgainstDummy(command.Password);
            Record(SecurityEventTypes.SignInFailed, user?.Id, now, detail: user is null ? "unknown_account" : "no_password");
            return AuthOutcome.Refused(AuthErrors.InvalidCredentials);
        }

        if (credential.IsLocked(now))
        {
            Record(SecurityEventTypes.SignInWhileLocked, user.Id, now);
            return AuthOutcome.Refused(AuthErrors.AccountLocked);
        }

        var check = hasher.Verify(credential.Hash, command.Password);
        if (check == PasswordCheck.Failed)
        {
            var lockedNow = credential.RecordFailure(now);
            Record(lockedNow ? SecurityEventTypes.AccountLocked : SecurityEventTypes.SignInFailed, user.Id, now, detail: "wrong_password");
            return AuthOutcome.Refused(lockedNow ? AuthErrors.AccountLocked : AuthErrors.InvalidCredentials);
        }

        if (check == PasswordCheck.SucceededNeedsRehash)
        {
            credential.Rehash(hasher.Hash(command.Password));
        }

        // The password was right; only now is it safe to say why the account cannot be used.
        var refusal = user.Status switch
        {
            AccountStatus.Active => null,
            AccountStatus.PendingVerification => AuthErrors.EmailNotVerified,
            AccountStatus.Suspended => AuthErrors.AccountSuspended,
            _ => AuthErrors.InvalidCredentials,
        };
        if (refusal is not null)
        {
            Record(SecurityEventTypes.SignInRefused, user.Id, now, detail: refusal.Code);
            return AuthOutcome.Refused(refusal);
        }

        // Two-step verification: anyone who turned it on, and every staff member (who must set it up first).
        var authenticator = await mfa.FindAuthenticatorAsync(user.Id, cancellationToken);
        MfaChallengePurpose? purpose = authenticator is { IsConfirmed: true } ? MfaChallengePurpose.Verify
            : await issuer.HoldsStaffRoleAsync(user.Id, cancellationToken) ? MfaChallengePurpose.Enrol
            : null;
        if (purpose is { } step)
        {
            var token = RefreshTokens.Generate();
            var challenge = MfaChallenge.Issue(user.Id, step, RefreshTokens.Hash(token), now);
            mfa.Add(challenge);

            // The failure count is kept until the second step passes. Clearing it here would let someone who knows the
            // password start over after every few wrong codes and never be locked out.
            Record(SecurityEventTypes.MfaChallengeIssued, user.Id, now, detail: step.ToString());
            return AuthOutcome.SecondStep(new IssuedMfaChallenge(token, step, challenge.ExpiresAt));
        }

        credential.RecordSuccess(now);
        return AuthOutcome.Granted(await issuer.CompleteSignInAsync(user, mfaVerified: false, now, cancellationToken));
    }

    private void Record(string type, Guid? userId, DateTimeOffset at, Guid? sessionId = null, string? detail = null) =>
        identity.Add(SecurityEvent.Create(type, userId, at, request.IpAddress, request.UserAgent, sessionId, detail));
}

/// <summary>Exchanges the refresh cookie for a new access token and a new refresh token (rotation).</summary>
public sealed record RefreshSession(string? RefreshToken) : ICommand<AuthOutcome>;

internal sealed class RefreshSessionHandler(
    IIdentityRepository identity,
    SessionIssuer issuer,
    ISessionStatusCache sessions,
    IRequestContext request,
    IClock clock) : ICommandHandler<RefreshSession, AuthOutcome>
{
    public async Task<Result<AuthOutcome>> Handle(RefreshSession command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(command.RefreshToken) || command.RefreshToken.Length > 200)
        {
            return AuthOutcome.Refused(AuthErrors.SessionEnded);
        }

        var now = clock.UtcNow;
        var hash = RefreshTokens.Hash(command.RefreshToken);
        var session = await identity.FindSessionByTokenAsync(hash, cancellationToken);

        if (session is null)
        {
            return await HandleUnknownTokenAsync(hash, now, cancellationToken);
        }

        if (!session.IsActive(now))
        {
            return AuthOutcome.Refused(AuthErrors.SessionEnded);
        }

        var user = await identity.FindUserAsync(session.UserId, cancellationToken);
        if (user is not { CanSignIn: true })
        {
            End(session, SessionEndReason.AccountStatusChanged, now);
            return AuthOutcome.Refused(AuthErrors.SessionEnded);
        }

        var refreshToken = issuer.Rotate(session, now);
        return AuthOutcome.Granted(await issuer.IssueAsync(session, refreshToken, cancellationToken));
    }

    private async Task<Result<AuthOutcome>> HandleUnknownTokenAsync(string hash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var replaced = await identity.FindSessionByRetiredTokenAsync(hash, cancellationToken);
        if (replaced is null || !replaced.IsActive(now))
        {
            return AuthOutcome.Refused(AuthErrors.SessionEnded);
        }

        if (replaced.WasRetiredWithinGrace(hash, now))
        {
            return AuthOutcome.Refused(AuthErrors.RefreshSuperseded);
        }

        // An old token came back after its replacement was issued: someone else may hold it. End the session.
        End(replaced, SessionEndReason.TokenReuse, now);
        identity.Add(SecurityEvent.Create(
            SecurityEventTypes.RefreshTokenReused, replaced.UserId, now, request.IpAddress, request.UserAgent, replaced.Id));
        return AuthOutcome.Refused(AuthErrors.SessionEnded);
    }

    private void End(Session session, SessionEndReason reason, DateTimeOffset at)
    {
        session.End(reason, at);
        sessions.Forget(session.Id);
    }
}

/// <summary>Ends the session behind the refresh cookie. Always succeeds, even with no or an unknown cookie.</summary>
public sealed record SignOut(string? RefreshToken) : ICommand<Unit>;

internal sealed class SignOutHandler(
    IIdentityRepository identity,
    ISessionStatusCache sessions,
    IRequestContext request,
    IClock clock) : ICommandHandler<SignOut, Unit>
{
    public async Task<Result<Unit>> Handle(SignOut command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(command.RefreshToken) || command.RefreshToken.Length > 200)
        {
            return Unit.Value;
        }

        var now = clock.UtcNow;
        var session = await identity.FindSessionByTokenAsync(RefreshTokens.Hash(command.RefreshToken), cancellationToken);
        if (session is not null && session.End(SessionEndReason.SignedOut, now))
        {
            sessions.Forget(session.Id);
            identity.Add(SecurityEvent.Create(
                SecurityEventTypes.SignedOut, session.UserId, now, request.IpAddress, request.UserAgent, session.Id));
        }

        return Unit.Value;
    }
}

/// <summary>Creates and rotates sessions and issues their tokens. Shared by sign-in and refresh.</summary>
internal sealed class SessionIssuer(
    IIdentityRepository identity,
    IAccessGrantsReader grants,
    IAccessTokenIssuer tokens,
    IRequestContext request)
{
    public (Session Session, string RefreshToken) Start(Guid userId, DateTimeOffset at, bool mfaVerified = false)
    {
        var refreshToken = RefreshTokens.Generate();
        var session = Session.Start(userId, RefreshTokens.Hash(refreshToken), at, request.UserAgent, request.IpAddress, mfaVerified);
        identity.Add(session);
        return (session, refreshToken);
    }

    /// <summary>Records the sign-in, starts the session and issues its tokens.</summary>
    public async Task<IssuedSession> CompleteSignInAsync(User user, bool mfaVerified, DateTimeOffset at, CancellationToken cancellationToken)
    {
        user.RecordSignIn(at);
        var (session, refreshToken) = Start(user.Id, at, mfaVerified);
        identity.Add(SecurityEvent.Create(
            SecurityEventTypes.SignInSucceeded, user.Id, at, request.IpAddress, request.UserAgent, session.Id, mfaVerified ? "mfa" : null));
        return await IssueAsync(session, refreshToken, cancellationToken);
    }

    public async Task<bool> HoldsStaffRoleAsync(Guid userId, CancellationToken cancellationToken) =>
        (await grants.ForUserAsync(userId, includeStaffRoles: true, cancellationToken)).Roles
            .Any(r => Authorization.Roles.Find(r)?.Kind == Domain.Access.RoleKind.Staff);

    public string Rotate(Session session, DateTimeOffset at)
    {
        var refreshToken = RefreshTokens.Generate();
        session.Rotate(RefreshTokens.Hash(refreshToken), at, request.IpAddress);
        return refreshToken;
    }

    public async Task<IssuedSession> IssueAsync(Session session, string refreshToken, CancellationToken cancellationToken)
    {
        // Roles and permissions are read fresh each time, so a change applies within one access-token lifetime.
        // Staff roles are left out unless this session passed two-step verification.
        var access = tokens.Issue(session.UserId, session.Id, await grants.ForUserAsync(session.UserId, session.MfaVerified, cancellationToken));
        return new IssuedSession(access.Value, access.ExpiresAt, refreshToken, session.RefreshExpiresAt);
    }
}

/// <summary>Ends every session when an account stops being active (suspension, deactivation).</summary>
internal sealed class EndSessionsWhenAccountStops(ISessionRevoker revoker) : IDomainEventHandler<UserStatusChanged>
{
    public async Task Handle(UserStatusChanged domainEvent, CancellationToken cancellationToken)
    {
        if (domainEvent.To != AccountStatus.Active)
        {
            await revoker.EndAllAsync(domainEvent.UserId, SessionEndReason.AccountStatusChanged, cancellationToken);
        }
    }
}

/// <summary>After commit, drops the cached "active" answer for an ended session (covers other code paths).</summary>
internal sealed class ForgetEndedSession(ISessionStatusCache sessions) : IDomainEventHandler<SessionEnded>
{
    public Task Handle(SessionEnded domainEvent, CancellationToken cancellationToken)
    {
        sessions.Forget(domainEvent.SessionId);
        return Task.CompletedTask;
    }
}
