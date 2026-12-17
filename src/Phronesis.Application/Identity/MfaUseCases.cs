using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Application.Identity;

public static class MfaErrors
{
    public static readonly Error WrongCode = new ValidationError(new Dictionary<string, string[]>
    {
        ["code"] = ["That code isn't right. Check the time on your phone is set automatically, or use a recovery code."],
    });

    public static readonly Error ChallengeEnded = Error.Unauthorized(
        "auth.mfa_challenge_ended",
        "This sign-in has expired or had too many wrong codes. Please sign in again.");

    public static readonly Error AlreadyEnabled = Error.Conflict("auth.mfa_already_enabled", "Two-step verification is already on.");

    public static readonly Error NotEnabled = Error.Conflict("auth.mfa_not_enabled", "Two-step verification is not on.");

    public static readonly Error NoSetUpInProgress = Error.Conflict(
        "auth.mfa_setup_not_started", "Start setting up two-step verification again.");

    public static readonly Error RequiredForStaff = Error.Forbidden(
        "auth.mfa_required_for_staff", "Staff accounts must keep two-step verification on.");
}

/// <summary>What an authenticator app needs: the QR code link, and the key for typing in by hand.</summary>
public sealed record MfaSetupResponse(string Secret, string OtpAuthUri);

/// <summary>Recovery codes are shown once, when created; only their hashes are kept.</summary>
public sealed record RecoveryCodesResponse(IReadOnlyList<string> RecoveryCodes);

public sealed record MfaStatusResponse(bool Enabled, int RecoveryCodesLeft, bool Required);

/// <summary>Like sign-in, these commit failure counts even when refusing, so <see cref="Refusal"/> carries the answer.</summary>
public sealed record MfaOutcome<T>(T? Value, Error? Refusal)
    where T : class;

public static class MfaOutcome
{
    public static MfaOutcome<T> Ok<T>(T value)
        where T : class => new(value, null);

    public static MfaOutcome<T> No<T>(Error refusal)
        where T : class => new(null, refusal);
}

/// <summary>Completing sign-in by setting up two-step verification: a session plus the new recovery codes.</summary>
public sealed record EnrolledSignIn(IssuedSession Session, IReadOnlyList<string> RecoveryCodes);

/// <summary>Shared checks for codes and set-up. Wrong codes count towards the password lockout.</summary>
internal sealed class MfaService(
    IIdentityRepository identity,
    IMfaRepository mfa,
    ISecretProtector protector,
    IPasswordHasher hasher,
    IRequestContext request,
    IClock clock)
{
    public DateTimeOffset Now => clock.UtcNow;

    /// <summary>
    /// Asks for the password again before the second step is set up, so someone who finds a signed-in device can't add
    /// their own app. A wrong password counts like a failed sign-in. Null when it is right.
    /// </summary>
    public async Task<Error?> CheckPasswordAsync(Guid userId, string password, Guid? sessionId, CancellationToken cancellationToken)
    {
        if (await identity.FindPasswordAsync(userId, cancellationToken) is not { } credential)
        {
            return AuthErrors.SessionEnded;
        }

        if (credential.IsLocked(Now))
        {
            return AuthErrors.AccountLocked;
        }

        if (hasher.Verify(credential.Hash, password) != PasswordCheck.Failed)
        {
            return null;
        }

        var lockedNow = credential.RecordFailure(Now);
        Record(lockedNow ? SecurityEventTypes.AccountLocked : SecurityEventTypes.MfaSetUpRefused, userId, sessionId);
        return lockedNow ? AuthErrors.AccountLocked : PasswordErrors.WrongCurrentPassword;
    }

    /// <summary>Accepts a current authenticator code (never the same one twice) or an unused recovery code.</summary>
    public bool AcceptCode(Authenticator authenticator, string code, Guid userId, Guid? sessionId)
    {
        if (RecoveryCodes.LooksLikeRecoveryCode(code))
        {
            if (!authenticator.TryUseRecoveryCode(RecoveryCodes.Hash(userId, code), Now))
            {
                return false;
            }

            Record(SecurityEventTypes.RecoveryCodeUsed, userId, sessionId, detail: $"{authenticator.RecoveryCodesLeft} left");
            return true;
        }

        var step = Totp.MatchingStep(protector.Unprotect(authenticator.ProtectedSecret), code, Now);
        return step is { } s && authenticator.TryUseStep(s);
    }

    /// <summary>Counts a wrong code. Returns the refusal to give: wrong code, or locked if this attempt locked the account.</summary>
    public async Task<Error> RejectAsync(Guid userId, Guid? sessionId, CancellationToken cancellationToken)
    {
        var credential = await identity.FindPasswordAsync(userId, cancellationToken);
        var lockedNow = credential?.RecordFailure(Now) ?? false;
        Record(lockedNow ? SecurityEventTypes.AccountLocked : SecurityEventTypes.MfaCodeFailed, userId, sessionId);
        return lockedNow ? AuthErrors.AccountLocked : MfaErrors.WrongCode;
    }

    public async Task<bool> IsLockedAsync(Guid userId, CancellationToken cancellationToken) =>
        (await identity.FindPasswordAsync(userId, cancellationToken))?.IsLocked(Now) ?? false;

    /// <summary>Begins (or restarts) setting up an authenticator app. A confirmed one must be turned off first.</summary>
    public async Task<Result<MfaSetupResponse>> StartSetUpAsync(User user, CancellationToken cancellationToken)
    {
        var existing = await mfa.FindAuthenticatorAsync(user.Id, cancellationToken);
        if (existing is { IsConfirmed: true })
        {
            return MfaErrors.AlreadyEnabled;
        }

        if (existing is not null)
        {
            mfa.Remove(existing);
        }

        var secret = Totp.NewSecret();
        mfa.Add(Authenticator.Start(user.Id, protector.Protect(secret), Now));
        return new MfaSetupResponse(Totp.ToBase32(secret), Totp.OtpAuthUri(secret, user.Email));
    }

    /// <summary>Confirms set-up with a code from the new app. Null when the code is wrong or nothing is being set up.</summary>
    public async Task<(IReadOnlyList<string>? Codes, Error? Error)> ConfirmSetUpAsync(
        User user, string code, Guid? sessionId, CancellationToken cancellationToken)
    {
        var pending = await mfa.FindAuthenticatorAsync(user.Id, cancellationToken);
        if (pending is null)
        {
            return (null, MfaErrors.NoSetUpInProgress);
        }

        if (pending.IsConfirmed)
        {
            return (null, MfaErrors.AlreadyEnabled);
        }

        var step = Totp.MatchingStep(protector.Unprotect(pending.ProtectedSecret), code, Now);
        if (step is not { } s)
        {
            return (null, await RejectAsync(user.Id, sessionId, cancellationToken));
        }

        var codes = RecoveryCodes.Generate();
        pending.Confirm(s, codes.Select(c => RecoveryCodes.Hash(user.Id, c)), Now);
        Record(SecurityEventTypes.MfaEnabled, user.Id, sessionId);
        return (codes, null);
    }

    public void Record(string type, Guid userId, Guid? sessionId, string? detail = null) =>
        identity.Add(SecurityEvent.Create(type, userId, Now, request.IpAddress, request.UserAgent, sessionId, detail));
}

/// <summary>Loads a still-usable sign-in challenge of the given purpose, with its (active) account.</summary>
internal sealed class ChallengeReader(IMfaRepository mfa, IIdentityRepository identity, IClock clock)
{
    public async Task<(MfaChallenge Challenge, User User)?> ReadAsync(string? token, MfaChallengePurpose purpose, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200)
        {
            return null;
        }

        var challenge = await mfa.FindChallengeAsync(RefreshTokens.Hash(token), cancellationToken);
        if (challenge is null || challenge.Purpose != purpose || !challenge.IsUsable(clock.UtcNow))
        {
            return null;
        }

        var user = await identity.FindUserAsync(challenge.UserId, cancellationToken);
        return user is { CanSignIn: true } ? (challenge, user) : null;
    }
}

internal sealed class MfaCodeValidator<T> : AbstractValidator<T>
    where T : IHasMfaCode
{
    public MfaCodeValidator() => RuleFor(c => c.Code).NotEmpty().WithMessage("Enter the code.").MaximumLength(20);
}

public interface IHasMfaCode
{
    string Code { get; }
}

internal sealed class StartMfaSetUpDuringSignInValidator : AbstractValidator<StartMfaSetUpDuringSignIn>
{
    public StartMfaSetUpDuringSignInValidator() =>
        RuleFor(c => c.ChallengeToken).NotEmpty().WithMessage("Sign in again to continue.").MaximumLength(200);
}

// ---------- sign-in: second step ----------

/// <summary>Completes sign-in with a code from the authenticator app, or a recovery code.</summary>
public sealed record VerifyMfaChallenge(string ChallengeToken, string Code) : ICommand<AuthOutcome>, IHasMfaCode;

internal sealed class VerifyMfaChallengeValidator : AbstractValidator<VerifyMfaChallenge>
{
    public VerifyMfaChallengeValidator()
    {
        Include(new MfaCodeValidator<VerifyMfaChallenge>());
        RuleFor(c => c.ChallengeToken).NotEmpty().WithMessage("Sign in again to continue.").MaximumLength(200);
    }
}

internal sealed class VerifyMfaChallengeHandler(
    ChallengeReader challenges,
    IMfaRepository mfa,
    IIdentityRepository identity,
    MfaService service,
    SessionIssuer issuer) : ICommandHandler<VerifyMfaChallenge, AuthOutcome>
{
    public async Task<Result<AuthOutcome>> Handle(VerifyMfaChallenge command, CancellationToken cancellationToken)
    {
        if (await challenges.ReadAsync(command.ChallengeToken, MfaChallengePurpose.Verify, cancellationToken) is not var (challenge, user))
        {
            return AuthOutcome.Refused(MfaErrors.ChallengeEnded);
        }

        if (await service.IsLockedAsync(user.Id, cancellationToken))
        {
            return AuthOutcome.Refused(AuthErrors.AccountLocked);
        }

        var authenticator = await mfa.FindAuthenticatorAsync(user.Id, cancellationToken);
        if (authenticator is not { IsConfirmed: true } || !service.AcceptCode(authenticator, command.Code, user.Id, null))
        {
            challenge.RecordFailure();
            return AuthOutcome.Refused(await service.RejectAsync(user.Id, null, cancellationToken));
        }

        challenge.Complete(service.Now);
        (await identity.FindPasswordAsync(user.Id, cancellationToken))?.RecordSuccess(service.Now);
        return AuthOutcome.Granted(await issuer.CompleteSignInAsync(user, mfaVerified: true, service.Now, cancellationToken));
    }
}

/// <summary>Staff without two-step verification set it up as part of signing in.</summary>
public sealed record StartMfaSetUpDuringSignIn(string ChallengeToken) : ICommand<MfaOutcome<MfaSetupResponse>>;

internal sealed class StartMfaSetUpDuringSignInHandler(ChallengeReader challenges, MfaService service)
    : ICommandHandler<StartMfaSetUpDuringSignIn, MfaOutcome<MfaSetupResponse>>
{
    public async Task<Result<MfaOutcome<MfaSetupResponse>>> Handle(StartMfaSetUpDuringSignIn command, CancellationToken cancellationToken)
    {
        if (await challenges.ReadAsync(command.ChallengeToken, MfaChallengePurpose.Enrol, cancellationToken) is not var (_, user))
        {
            return MfaOutcome.No<MfaSetupResponse>(MfaErrors.ChallengeEnded);
        }

        var started = await service.StartSetUpAsync(user, cancellationToken);
        return started.IsSuccess ? MfaOutcome.Ok(started.Value) : MfaOutcome.No<MfaSetupResponse>(started.Error);
    }
}

public sealed record ConfirmMfaSetUpDuringSignIn(string ChallengeToken, string Code) : ICommand<MfaOutcome<EnrolledSignIn>>, IHasMfaCode;

internal sealed class ConfirmMfaSetUpDuringSignInValidator : AbstractValidator<ConfirmMfaSetUpDuringSignIn>
{
    public ConfirmMfaSetUpDuringSignInValidator()
    {
        Include(new MfaCodeValidator<ConfirmMfaSetUpDuringSignIn>());
        RuleFor(c => c.ChallengeToken).NotEmpty().WithMessage("Sign in again to continue.").MaximumLength(200);
    }
}

internal sealed class ConfirmMfaSetUpDuringSignInHandler(
    ChallengeReader challenges,
    IIdentityRepository identity,
    MfaService service,
    SessionIssuer issuer) : ICommandHandler<ConfirmMfaSetUpDuringSignIn, MfaOutcome<EnrolledSignIn>>
{
    public async Task<Result<MfaOutcome<EnrolledSignIn>>> Handle(ConfirmMfaSetUpDuringSignIn command, CancellationToken cancellationToken)
    {
        if (await challenges.ReadAsync(command.ChallengeToken, MfaChallengePurpose.Enrol, cancellationToken) is not var (challenge, user))
        {
            return MfaOutcome.No<EnrolledSignIn>(MfaErrors.ChallengeEnded);
        }

        if (await service.IsLockedAsync(user.Id, cancellationToken))
        {
            return MfaOutcome.No<EnrolledSignIn>(AuthErrors.AccountLocked);
        }

        var (codes, error) = await service.ConfirmSetUpAsync(user, command.Code, null, cancellationToken);
        if (error is not null)
        {
            challenge.RecordFailure();
            return MfaOutcome.No<EnrolledSignIn>(error);
        }

        challenge.Complete(service.Now);
        (await identity.FindPasswordAsync(user.Id, cancellationToken))?.RecordSuccess(service.Now);
        var session = await issuer.CompleteSignInAsync(user, mfaVerified: true, service.Now, cancellationToken);
        return MfaOutcome.Ok(new EnrolledSignIn(session, codes!));
    }
}

// ---------- signed in: account settings ----------

public sealed record GetMfaStatus : IQuery<MfaStatusResponse>;

internal sealed class GetMfaStatusHandler(ICurrentUser current, IMfaRepository mfa, SessionIssuer issuer)
    : IQueryHandler<GetMfaStatus, MfaStatusResponse>
{
    public async Task<Result<MfaStatusResponse>> Handle(GetMfaStatus query, CancellationToken cancellationToken)
    {
        var authenticator = await mfa.FindAuthenticatorAsync(current.RequiredUserId, cancellationToken);
        var enabled = authenticator is { IsConfirmed: true };
        return new MfaStatusResponse(
            enabled,
            enabled ? authenticator!.RecoveryCodesLeft : 0,
            await issuer.HoldsStaffRoleAsync(current.RequiredUserId, cancellationToken));
    }
}

public sealed record StartMfaSetUp(string CurrentPassword) : ICommand<MfaOutcome<MfaSetupResponse>>;

internal sealed class StartMfaSetUpValidator : AbstractValidator<StartMfaSetUp>
{
    public StartMfaSetUpValidator() =>
        RuleFor(c => c.CurrentPassword).NotEmpty().WithMessage("Enter your current password.").MaximumLength(1024);
}

internal sealed class StartMfaSetUpHandler(ICurrentUser current, IIdentityRepository identity, MfaService service)
    : ICommandHandler<StartMfaSetUp, MfaOutcome<MfaSetupResponse>>
{
    public async Task<Result<MfaOutcome<MfaSetupResponse>>> Handle(StartMfaSetUp command, CancellationToken cancellationToken)
    {
        if (await identity.FindUserAsync(current.RequiredUserId, cancellationToken) is not { CanSignIn: true } user)
        {
            return MfaOutcome.No<MfaSetupResponse>(AuthErrors.SessionEnded);
        }

        if (await service.CheckPasswordAsync(user.Id, command.CurrentPassword, current.SessionId, cancellationToken) is { } refused)
        {
            return MfaOutcome.No<MfaSetupResponse>(refused);
        }

        var started = await service.StartSetUpAsync(user, cancellationToken);
        return started.IsSuccess ? MfaOutcome.Ok(started.Value) : MfaOutcome.No<MfaSetupResponse>(started.Error);
    }
}

public sealed record ConfirmMfaSetUp(string Code) : ICommand<MfaOutcome<RecoveryCodesResponse>>, IHasMfaCode;

internal sealed class ConfirmMfaSetUpValidator : AbstractValidator<ConfirmMfaSetUp>
{
    public ConfirmMfaSetUpValidator() => Include(new MfaCodeValidator<ConfirmMfaSetUp>());
}

internal sealed class ConfirmMfaSetUpHandler(ICurrentUser current, IIdentityRepository identity, MfaService service)
    : ICommandHandler<ConfirmMfaSetUp, MfaOutcome<RecoveryCodesResponse>>
{
    public async Task<Result<MfaOutcome<RecoveryCodesResponse>>> Handle(ConfirmMfaSetUp command, CancellationToken cancellationToken)
    {
        var user = await identity.FindUserAsync(current.RequiredUserId, cancellationToken);
        if (user is not { CanSignIn: true })
        {
            return MfaOutcome.No<RecoveryCodesResponse>(AuthErrors.SessionEnded);
        }

        if (await service.IsLockedAsync(user.Id, cancellationToken))
        {
            return MfaOutcome.No<RecoveryCodesResponse>(AuthErrors.AccountLocked);
        }

        var (codes, error) = await service.ConfirmSetUpAsync(user, command.Code, current.SessionId, cancellationToken);
        if (error is not null)
        {
            return MfaOutcome.No<RecoveryCodesResponse>(error);
        }

        // This session has now proved the second step, so staff access applies from the next token.
        if (current.SessionId is { } sid && await identity.FindSessionAsync(sid, cancellationToken) is { } session)
        {
            session.MarkMfaVerified();
        }

        return MfaOutcome.Ok(new RecoveryCodesResponse(codes!));
    }
}

/// <summary>New recovery codes (the old ones stop working). Needs a current code from the app.</summary>
public sealed record RegenerateRecoveryCodes(string Code) : ICommand<MfaOutcome<RecoveryCodesResponse>>, IHasMfaCode;

internal sealed class RegenerateRecoveryCodesValidator : AbstractValidator<RegenerateRecoveryCodes>
{
    public RegenerateRecoveryCodesValidator() => Include(new MfaCodeValidator<RegenerateRecoveryCodes>());
}

internal sealed class RegenerateRecoveryCodesHandler(ICurrentUser current, IMfaRepository mfa, MfaService service)
    : ICommandHandler<RegenerateRecoveryCodes, MfaOutcome<RecoveryCodesResponse>>
{
    public async Task<Result<MfaOutcome<RecoveryCodesResponse>>> Handle(RegenerateRecoveryCodes command, CancellationToken cancellationToken)
    {
        var userId = current.RequiredUserId;
        if (await service.IsLockedAsync(userId, cancellationToken))
        {
            return MfaOutcome.No<RecoveryCodesResponse>(AuthErrors.AccountLocked);
        }

        var authenticator = await mfa.FindAuthenticatorAsync(userId, cancellationToken);
        if (authenticator is not { IsConfirmed: true })
        {
            return MfaOutcome.No<RecoveryCodesResponse>(MfaErrors.NotEnabled);
        }

        if (!service.AcceptCode(authenticator, command.Code, userId, current.SessionId))
        {
            return MfaOutcome.No<RecoveryCodesResponse>(await service.RejectAsync(userId, current.SessionId, cancellationToken));
        }

        var codes = RecoveryCodes.Generate();
        authenticator.ReplaceRecoveryCodes(codes.Select(c => RecoveryCodes.Hash(userId, c)));
        service.Record(SecurityEventTypes.RecoveryCodesRegenerated, userId, current.SessionId);
        return MfaOutcome.Ok(new RecoveryCodesResponse(codes));
    }
}

/// <summary>Turns two-step verification off (learners, guardians and teachers only). Needs a current code.</summary>
public sealed record DisableMfa(string Code) : ICommand<MfaOutcome<MfaStatusResponse>>, IHasMfaCode;

internal sealed class DisableMfaValidator : AbstractValidator<DisableMfa>
{
    public DisableMfaValidator() => Include(new MfaCodeValidator<DisableMfa>());
}

internal sealed class DisableMfaHandler(ICurrentUser current, IMfaRepository mfa, MfaService service, SessionIssuer issuer)
    : ICommandHandler<DisableMfa, MfaOutcome<MfaStatusResponse>>
{
    public async Task<Result<MfaOutcome<MfaStatusResponse>>> Handle(DisableMfa command, CancellationToken cancellationToken)
    {
        var userId = current.RequiredUserId;
        if (await issuer.HoldsStaffRoleAsync(userId, cancellationToken))
        {
            return MfaOutcome.No<MfaStatusResponse>(MfaErrors.RequiredForStaff);
        }

        if (await service.IsLockedAsync(userId, cancellationToken))
        {
            return MfaOutcome.No<MfaStatusResponse>(AuthErrors.AccountLocked);
        }

        var authenticator = await mfa.FindAuthenticatorAsync(userId, cancellationToken);
        if (authenticator is not { IsConfirmed: true })
        {
            return MfaOutcome.No<MfaStatusResponse>(MfaErrors.NotEnabled);
        }

        if (!service.AcceptCode(authenticator, command.Code, userId, current.SessionId))
        {
            return MfaOutcome.No<MfaStatusResponse>(await service.RejectAsync(userId, current.SessionId, cancellationToken));
        }

        authenticator.Disable(service.Now);
        mfa.Remove(authenticator);
        service.Record(SecurityEventTypes.MfaDisabled, userId, current.SessionId);
        return MfaOutcome.Ok(new MfaStatusResponse(false, 0, false));
    }
}

// ---------- security alerts ----------

internal sealed class AlertOnMfaChanges(IIdentityRepository identity, IIdentityEmails emails, IWebLinks links)
    : IDomainEventHandler<MfaEnabled>, IDomainEventHandler<MfaDisabled>, IDomainEventHandler<RecoveryCodeUsed>, IDomainEventHandler<MfaResetByStaff>
{
    public Task Handle(MfaResetByStaff domainEvent, CancellationToken cancellationToken) =>
        Send(domainEvent.UserId, "Your two-step verification was reset",
            "Phronesis staff reset two-step verification on your account, as you asked, and signed you out everywhere. Next time you sign in, you'll add your authenticator app again.",
            cancellationToken);

    public Task Handle(MfaEnabled domainEvent, CancellationToken cancellationToken) =>
        Send(domainEvent.UserId, "Two-step verification is on",
            "Two-step verification was turned on for your Phronesis Homeschool account. From now on, signing in needs a code from your authenticator app.",
            cancellationToken);

    public Task Handle(MfaDisabled domainEvent, CancellationToken cancellationToken) =>
        Send(domainEvent.UserId, "Two-step verification was turned off",
            "Two-step verification was turned off for your Phronesis Homeschool account. Signing in now needs only your password.",
            cancellationToken);

    public Task Handle(RecoveryCodeUsed domainEvent, CancellationToken cancellationToken) =>
        Send(domainEvent.UserId, "A recovery code was used",
            $"A recovery code was used to sign in to your Phronesis Homeschool account. You have {domainEvent.CodesLeft} left; you can make new ones in your account settings.",
            cancellationToken);

    private async Task Send(Guid userId, string subject, string message, CancellationToken cancellationToken)
    {
        if (await identity.FindUserAsync(userId, cancellationToken) is { } user)
        {
            await emails.SendSecurityAlertAsync(new EmailRecipient(user.Email, user.DisplayName), subject, message, links.ForgotPassword(), cancellationToken);
        }
    }
}
