using FluentValidation;
using Phronesis.Application.Abstractions;
using Phronesis.Application.Authorization;
using Phronesis.Application.Compliance;
using Phronesis.Domain.Common;
using Phronesis.Domain.Compliance;
using Phronesis.Domain.Identity;
using EmailAddress = Phronesis.Domain.Identity.EmailAddress;
using EmailRecipient = Phronesis.Application.Abstractions.EmailAddress;

namespace Phronesis.Application.Identity;

/// <summary>
/// Who is signing up. Staff are invited. Teacher sign-up opens with the teacher-applications module; buyer sign-up
/// (members of the public buying exam papers) with the exam papers store.
/// </summary>
public enum AccountType
{
    Learner,
    Guardian,
    Teacher,
    Buyer,
}

/// <summary>Links the API puts in emails. They point at the web app (<c>Web:BaseUrl</c>).</summary>
public interface IWebLinks
{
    Uri VerifyEmail(string token);

    Uri ResetPassword(string token);

    Uri ForgotPassword();

    Uri ConfirmEmailChange(string token);

    Uri UndoEmailChange(string token);

    Uri SignIn();
}

/// <summary>Account emails (Razor templates in Infrastructure). Sent from outbox handlers only.</summary>
public interface IIdentityEmails
{
    Task SendVerificationAsync(EmailRecipient to, Uri link, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    Task SendSignUpAttemptAsync(EmailRecipient to, Uri signInLink, CancellationToken cancellationToken);

    Task SendPasswordResetAsync(EmailRecipient to, Uri link, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <param name="resetLink">Where to go if the change wasn't them.</param>
    Task SendPasswordChangedAsync(EmailRecipient to, DateTimeOffset changedAt, Uri resetLink, CancellationToken cancellationToken);

    /// <summary>To the new address: confirm it is yours and the account moves to it.</summary>
    Task SendEmailChangeConfirmationAsync(EmailRecipient to, Uri link, DateTimeOffset expiresAt, CancellationToken cancellationToken);

    /// <summary>To the previous address: the account moved to <paramref name="newEmail"/>, with a link to undo it.</summary>
    Task SendEmailChangedAsync(EmailRecipient to, string newEmail, DateTimeOffset changedAt, Uri undoLink, DateTimeOffset undoExpiresAt, CancellationToken cancellationToken);

    /// <summary>To the holder of an address someone tried to move another account to. Nothing changed for them.</summary>
    Task SendEmailInUseAsync(EmailRecipient to, Uri signInLink, CancellationToken cancellationToken);

    /// <summary>A change to how the account is protected, with a way back in if it wasn't them.</summary>
    Task SendSecurityAlertAsync(EmailRecipient to, string subject, string message, Uri resetLink, CancellationToken cancellationToken);
}

/// <summary>Grants a catalogued role to a new account (no separation-of-duties rules apply to member roles).</summary>
public interface IRoleGranter
{
    Task GrantAsync(Guid userId, RoleDefinition role, Guid? grantedBy, DateTimeOffset at, CancellationToken cancellationToken);
}

public interface IVerificationTokenRepository
{
    Task<VerificationToken?> FindAsync(string tokenHash, TokenPurpose purpose, CancellationToken cancellationToken);

    Task<IReadOnlyList<VerificationToken>> UsableForAsync(Guid userId, TokenPurpose purpose, DateTimeOffset at, CancellationToken cancellationToken);

    Task<DateTimeOffset?> LastIssuedAtAsync(Guid userId, TokenPurpose purpose, CancellationToken cancellationToken);

    void Add(VerificationToken token);
}

/// <summary>The same answer whether the address was new or already registered (no account enumeration).</summary>
public sealed record RegistrationResponse(string Email);

public sealed record Register(
    AccountType AccountType,
    string DisplayName,
    string Email,
    string Password,
    int TermsVersion,
    int PrivacyVersion) : ICommand<RegistrationResponse>;

internal sealed class RegisterValidator : AbstractValidator<Register>
{
    public RegisterValidator()
    {
        RuleFor(c => c.AccountType).IsInEnum().WithMessage("Choose who the account is for.");
        RuleFor(c => c.DisplayName).NotEmpty().WithMessage("Enter your name.")
            .MaximumLength(User.MaxDisplayNameLength).WithMessage($"Keep your name to {User.MaxDisplayNameLength} characters.");
        RuleFor(c => c.Email).NotEmpty().WithMessage("Enter your email address.")
            .Must(e => EmailAddress.Create(e).IsSuccess).WithMessage("Enter a valid email address.");
        RuleFor(c => c.Password).Must(p => PasswordRules.Check(p) is null)
            .WithMessage($"Use {PasswordRules.MinLength} to {PasswordRules.MaxLength} characters. A short sentence you will remember works well.");
        RuleFor(c => c.TermsVersion).GreaterThan(0).WithMessage("Accept the terms of use and privacy notice to continue.");
        RuleFor(c => c.PrivacyVersion).GreaterThan(0).WithMessage("Accept the terms of use and privacy notice to continue.");
    }
}

public static class RegistrationErrors
{
    /// <summary>Sign-up cannot open until Phronesis has published its terms and privacy notice.</summary>
    public static readonly Error NotOpen =
        Error.Conflict("identity.registration_not_open", "Sign-up is not open yet. Please try again later.");

    /// <summary>Teacher accounts open with the teacher-applications module.</summary>
    public static readonly Error TeachersNotOpen =
        Error.Conflict("identity.teacher_registration_not_open", "Applications to teach are not open yet. Please try again later.");

    /// <summary>Buyer accounts open with the exam papers store.</summary>
    public static readonly Error BuyersNotOpen =
        Error.Conflict("identity.buyer_registration_not_open", "The exam papers store is not open yet. Please try again later.");
}

internal sealed class RegisterHandler(
    IIdentityRepository identity,
    IPasswordHasher hasher,
    PasswordPolicy policy,
    IRoleGranter roles,
    AgreementStatus agreements,
    ILegalDocumentRepository documents,
    IRequestContext request,
    Features.IFeatureFlags features,
    IClock clock) : ICommandHandler<Register, RegistrationResponse>
{
    public async Task<Result<RegistrationResponse>> Handle(Register command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        if (command.AccountType == AccountType.Teacher
            && !await features.IsEnabledAsync(Features.Features.TeacherApplications.Key, cancellationToken))
        {
            return RegistrationErrors.TeachersNotOpen;
        }

        if (command.AccountType == AccountType.Buyer
            && !await features.IsEnabledAsync(Features.Features.ExamStore.Key, cancellationToken))
        {
            return RegistrationErrors.BuyersNotOpen;
        }

        var current = await documents.CurrentOfEachKindAsync(cancellationToken);
        if (!current.Any(d => d.Kind == LegalDocumentKind.Terms) || !current.Any(d => d.Kind == LegalDocumentKind.Privacy))
        {
            return RegistrationErrors.NotOpen;
        }

        // Checked before looking the address up, so a weak password gets the same answer either way.
        if (await policy.CheckAsync(command.Password, "password", command.Email, command.DisplayName, cancellationToken) is { } weak)
        {
            return weak;
        }

        // Hash first, whatever happens next, so both paths take the same time.
        var hash = hasher.Hash(command.Password);
        var created = User.Create(command.Email, command.DisplayName, now);
        if (created.IsFailure)
        {
            return created.Error;
        }

        var user = created.Value;
        var existing = await identity.FindUserByEmailAsync(user.NormalizedEmail, cancellationToken);
        if (existing is not null)
        {
            // Never confirmed: they probably lost the email, so send a fresh link. Otherwise tell the holder.
            if (!existing.RequestVerificationEmail(now))
            {
                existing.NoteSignUpAttempt(now);
            }

            return new RegistrationResponse(user.Email);
        }

        var versions = new Dictionary<LegalDocumentKind, int>
        {
            [LegalDocumentKind.Terms] = command.TermsVersion,
            [LegalDocumentKind.Privacy] = command.PrivacyVersion,
        };
        if (await agreements.AcceptAsync(user.Id, versions, now, request.IpAddress, request.UserAgent, cancellationToken) is { } outdated)
        {
            return outdated;
        }

        identity.Add(user);
        identity.Add(PasswordCredential.Create(user.Id, hash, now));
        var role = command.AccountType switch
        {
            AccountType.Guardian => Authorization.Roles.Guardian,
            AccountType.Teacher => Authorization.Roles.Teacher,
            AccountType.Buyer => Authorization.Roles.Buyer,
            _ => Authorization.Roles.Learner,
        };
        await roles.GrantAsync(user.Id, role, null, now, cancellationToken);
        user.RequestVerificationEmail(now);
        return new RegistrationResponse(user.Email);
    }
}

public static class VerificationErrors
{
    public static readonly Error LinkInvalid = Error.Failure(
        "identity.verification_link_invalid",
        "This link has expired or has already been used. Ask for a new one below.");
}

public sealed record VerifyEmail(string Token) : ICommand<Unit>;

internal sealed class VerifyEmailHandler(
    IVerificationTokenRepository tokens,
    IIdentityRepository identity,
    IClock clock) : ICommandHandler<VerifyEmail, Unit>
{
    public async Task<Result<Unit>> Handle(VerifyEmail command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(command.Token) || command.Token.Length > 200)
        {
            return VerificationErrors.LinkInvalid;
        }

        var now = clock.UtcNow;
        var token = await tokens.FindAsync(RefreshTokens.Hash(command.Token), TokenPurpose.EmailVerification, cancellationToken);
        if (token is null || !token.Consume(now))
        {
            return VerificationErrors.LinkInvalid;
        }

        var user = await identity.FindUserAsync(token.UserId, cancellationToken);
        if (user is null || user.VerifyEmail(now).IsFailure)
        {
            return VerificationErrors.LinkInvalid;
        }

        return Unit.Value;
    }
}

/// <summary>Sends a new verification link. Always succeeds, so it reveals nothing about the address.</summary>
public sealed record ResendVerification(string Email) : ICommand<Unit>;

internal sealed class ResendVerificationHandler(
    IIdentityRepository identity,
    IVerificationTokenRepository tokens,
    IClock clock) : ICommandHandler<ResendVerification, Unit>
{
    public async Task<Result<Unit>> Handle(ResendVerification command, CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var user = await identity.FindUserByEmailAsync(EmailAddress.Normalize(command.Email ?? string.Empty), cancellationToken);
        if (user is not { Status: AccountStatus.PendingVerification })
        {
            return Unit.Value;
        }

        var last = await tokens.LastIssuedAtAsync(user.Id, TokenPurpose.EmailVerification, cancellationToken);
        if (last is null || now - last >= VerificationPolicy.ResendInterval)
        {
            user.RequestVerificationEmail(now);
        }

        return Unit.Value;
    }
}

/// <summary>
/// After commit: issues a fresh link (withdrawing older ones) and emails it. The plaintext token exists
/// only in memory here and in the email; the outbox and database hold no usable secret.
/// </summary>
internal sealed class SendVerificationEmail(
    IIdentityRepository identity,
    IVerificationTokenRepository tokens,
    IUnitOfWork unitOfWork,
    IIdentityEmails emails,
    IWebLinks links,
    IClock clock) : IDomainEventHandler<VerificationEmailRequested>
{
    public async Task Handle(VerificationEmailRequested domainEvent, CancellationToken cancellationToken)
    {
        var issued = await unitOfWork.ExecuteInTransaction(async ct =>
        {
            var user = await identity.FindUserAsync(domainEvent.UserId, ct);
            if (user is not { Status: AccountStatus.PendingVerification })
            {
                return Result.Success<(User, string, DateTimeOffset)?>(null);
            }

            var now = clock.UtcNow;
            foreach (var old in await tokens.UsableForAsync(user.Id, TokenPurpose.EmailVerification, now, ct))
            {
                old.Consume(now);
            }

            var token = RefreshTokens.Generate();
            var record = VerificationToken.Issue(user.Id, TokenPurpose.EmailVerification, RefreshTokens.Hash(token), now, VerificationPolicy.EmailVerificationLifetime);
            tokens.Add(record);
            return Result.Success<(User, string, DateTimeOffset)?>((user, token, record.ExpiresAt));
        }, cancellationToken);

        if (issued.Value is var (user, plaintext, expiresAt))
        {
            await emails.SendVerificationAsync(new EmailRecipient(user.Email, user.DisplayName), links.VerifyEmail(plaintext), expiresAt, cancellationToken);
        }
    }
}

internal sealed class TellAccountHolderAboutSignUpAttempt(IIdentityRepository identity, IIdentityEmails emails, IWebLinks links)
    : IDomainEventHandler<SignUpAttemptedForExistingAccount>
{
    public async Task Handle(SignUpAttemptedForExistingAccount domainEvent, CancellationToken cancellationToken)
    {
        if (await identity.FindUserAsync(domainEvent.UserId, cancellationToken) is { Status: not AccountStatus.Deactivated } user)
        {
            await emails.SendSignUpAttemptAsync(new EmailRecipient(user.Email, user.DisplayName), links.SignIn(), cancellationToken);
        }
    }
}
