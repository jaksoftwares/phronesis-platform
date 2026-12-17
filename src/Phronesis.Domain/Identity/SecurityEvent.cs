using Phronesis.Domain.Common;

namespace Phronesis.Domain.Identity;

/// <summary>Stable codes for security events. Never rename one that has shipped (reports and alerts use them).</summary>
public static class SecurityEventTypes
{
    /// <summary>Every code below, for filters in the Staff Console.</summary>
    public static IReadOnlyList<string> All { get; } = typeof(SecurityEventTypes)
        .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Where(f => f.IsLiteral && f.FieldType == typeof(string))
        .Select(f => (string)f.GetRawConstantValue()!)
        .Order(StringComparer.Ordinal)
        .ToList();

    public const string SignInSucceeded = "auth.sign_in_succeeded";

    /// <summary>Wrong password, or no such account (the user ID is then empty).</summary>
    public const string SignInFailed = "auth.sign_in_failed";

    /// <summary>The password was right but the account may not sign in (pending, suspended, deactivated).</summary>
    public const string SignInRefused = "auth.sign_in_refused";

    public const string AccountLocked = "auth.account_locked";

    /// <summary>An attempt while locked; the password is not checked.</summary>
    public const string SignInWhileLocked = "auth.sign_in_while_locked";

    public const string SignedOut = "auth.signed_out";

    public const string RefreshTokenReused = "auth.refresh_token_reused";

    public const string SessionsRevoked = "auth.sessions_revoked";

    public const string PasswordResetRequested = "auth.password_reset_requested";

    /// <summary>Set through an emailed reset link.</summary>
    public const string PasswordReset = "auth.password_reset";

    /// <summary>Changed while signed in, with the current password.</summary>
    public const string PasswordChanged = "auth.password_changed";

    /// <summary>The password was right; a code from the authenticator app (or set-up) is now required.</summary>
    public const string MfaChallengeIssued = "auth.mfa_challenge_issued";

    /// <summary>A wrong two-step code (counts towards lockout).</summary>
    public const string MfaCodeFailed = "auth.mfa_code_failed";

    public const string MfaEnabled = "auth.mfa_enabled";

    public const string MfaDisabled = "auth.mfa_disabled";

    /// <summary>A wrong password when starting to set up two-step verification.</summary>
    public const string MfaSetUpRefused = "auth.mfa_set_up_refused";

    public const string RecoveryCodeUsed = "auth.recovery_code_used";

    public const string RecoveryCodesRegenerated = "auth.recovery_codes_regenerated";

    /// <summary>A wrong current password when changing it (counts towards lockout).</summary>
    public const string PasswordChangeFailed = "auth.password_change_failed";

    /// <summary>One session ended from the device list.</summary>
    public const string SessionRevoked = "auth.session_revoked";

    public const string EmailChangeRequested = "auth.email_change_requested";

    /// <summary>A wrong current password when changing the email address (counts towards lockout).</summary>
    public const string EmailChangeFailed = "auth.email_change_failed";

    public const string EmailChanged = "auth.email_changed";

    /// <summary>The previous address reversed a change; every session ends.</summary>
    public const string EmailChangeUndone = "auth.email_change_undone";

    /// <summary>Staff cleared the account's authenticator app; it is set up again at the next sign-in.</summary>
    public const string MfaResetByStaff = "auth.mfa_reset_by_staff";

    public const string RoleGranted = "access.role_granted";

    public const string RoleRemoved = "access.role_removed";

    public const string AccountSuspended = "account.suspended";

    public const string AccountReactivated = "account.reactivated";

    /// <summary>A staff invitation was accepted and the account created.</summary>
    public const string StaffInvitationAccepted = "account.staff_invitation_accepted";
}

/// <summary>
/// An append-only record of something security-relevant about an account (decisions P2.9). Distinct from the
/// audit trail, which records staff actions on data: these are the account holder's own sign-in activity.
/// Never holds passwords, tokens or the email address typed.
/// </summary>
public sealed class SecurityEvent : Entity
{
    public const int MaxDetailLength = 200;

    private SecurityEvent()
    {
    }

    private SecurityEvent(string type, Guid? userId, Guid? sessionId, DateTimeOffset at, string? ipAddress, string? userAgent, string? detail)
    {
        Type = type;
        UserId = userId;
        SessionId = sessionId;
        OccurredAt = at;
        IpAddress = ipAddress is { Length: > 45 } ? ipAddress[..45] : ipAddress;
        UserAgent = userAgent is { Length: > SessionPolicy.MaxUserAgentLength } ? userAgent[..SessionPolicy.MaxUserAgentLength] : userAgent;
        Detail = detail is { Length: > MaxDetailLength } ? detail[..MaxDetailLength] : detail;
    }

    public string Type { get; private set; } = string.Empty;

    public Guid? UserId { get; private set; }

    public Guid? SessionId { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    public string? IpAddress { get; private set; }

    public string? UserAgent { get; private set; }

    /// <summary>A short machine-readable qualifier, e.g. the refusal code or <c>unknown_account</c>.</summary>
    public string? Detail { get; private set; }

    public static SecurityEvent Create(
        string type, Guid? userId, DateTimeOffset at, string? ipAddress, string? userAgent, Guid? sessionId = null, string? detail = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        return new SecurityEvent(type, userId, sessionId, at, ipAddress, userAgent, detail);
    }
}
