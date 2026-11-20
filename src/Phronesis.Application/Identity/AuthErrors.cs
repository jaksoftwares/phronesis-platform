using Phronesis.Domain.Common;
using Phronesis.Domain.Identity;

namespace Phronesis.Application.Identity;

/// <summary>Refusals from sign-in and session refresh. Codes are a public contract (the web app branches on them).</summary>
public static class AuthErrors
{
    /// <summary>Same answer for a wrong password, an unknown email and a closed account, so none can be told apart.</summary>
    public static readonly Error InvalidCredentials =
        Error.Unauthorized("auth.invalid_credentials", "The email address or password is incorrect.");

    public static readonly Error AccountLocked = Error.Forbidden(
        "auth.account_locked",
        $"Too many incorrect attempts. For your security, signing in is paused for {LockoutPolicy.Duration.TotalMinutes:0} minutes. If you have forgotten your password, you can reset it now.");

    public static readonly Error EmailNotVerified = Error.Forbidden(
        "auth.email_not_verified",
        "Please confirm your email address first, using the link we sent you.");

    public static readonly Error AccountSuspended = Error.Forbidden(
        "auth.account_suspended",
        "This account is suspended. Please contact Phronesis support.");

    public static readonly Error SessionEnded =
        Error.Unauthorized("auth.session_ended", "Your session has ended. Please sign in again.");

    /// <summary>Another tab refreshed a moment earlier; retrying with the new cookie succeeds.</summary>
    public static readonly Error RefreshSuperseded =
        Error.Unauthorized("auth.refresh_superseded", "Your session was refreshed in another tab. Try again.");
}
