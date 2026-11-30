# ADR 0007: Token and session design

| Status | Date | Related |
|---|---|---|
| Accepted | 2026-11-20 | Audit C-02, C-06, C-07 |

## Context

The legacy implementation returned refresh tokens in response bodies, stored them in plaintext, kept access tokens in localStorage, read user identity from a claim that did not exist and logged passwords.

## Decision

Short-lived access JWT (about 10 minutes) held in browser memory only. Refresh token: random 256-bit, stored hashed, rotated on every use with reuse detection, sent only as an `HttpOnly; Secure; SameSite=Lax` cookie, never in a body. Sessions are listed and revocable, and all revoked on password reset or suspension. MFA (TOTP) is mandatory for staff. Verification and reset tokens are hashed and single-use. One `ICurrentUser` abstraction is the only way code learns the caller. Request bodies are never logged.

## Consequences

Removes the identified token-theft and identity bugs. The frontend must bootstrap the session on load via the refresh cookie.

## Implementation notes (Phase 2, slice 2.2)

- **Two tabs refreshing at once.** A replaced refresh token presented again within 30 seconds is refused with `auth.refresh_superseded` and the session survives; the browser retries once with the newer cookie. Later reuse is treated as theft and ends the session.
- **Access tokens stop at once.** Each access token carries its session ID (`sid`), and every request checks that the session is still active (cached for at most 30 seconds, cleared immediately on sign-out or revocation on the same instance). Signing out, suspension or detected theft therefore take effect without waiting for the token to expire.
- **Lifetimes.** Sessions end 30 days after sign-in, or after 7 days without use. Five wrong passwords lock sign-in for 15 minutes.
- **Cookie.** `__Secure-phronesis_session`, `HttpOnly; Secure; SameSite=Lax; Path=/api/v1/auth`. Refresh and sign-out also require an `Origin` header naming the web app.

## Implementation notes (Phase 2, slice 2.4)

- **Password policy** (NIST SP 800-63B style): 12 to 128 characters, no composition rules, not the email address or name, and not a password known from public breaches.
- **Breached-password check.** Have I Been Pwned "Pwned Passwords" range API with k-anonymity: only the first five characters of the password's SHA-1 hash leave the server, with response padding. No email, name or IP address is sent. If the service can't be reached within 3 seconds the password is accepted and a warning is logged (fail open), so an outage never blocks sign-up or reset. Setting: `BreachedPasswords:Enabled`.
- **Reset** links are single-use, hashed and valid for one hour; setting a new password ends every session and clears any lockout. **Changing** the password while signed in requires the current one (wrong attempts count towards lockout) and ends every other session. Both send a "your password was changed" email.

## Implementation notes (Phase 2, slice 2.5)

- **Two-step verification** uses authenticator-app codes (TOTP, RFC 6238: HMAC-SHA1, 6 digits, 30-second steps, one step of tolerance either way). A code's time step is never accepted twice. The shared secret is encrypted at rest with AES-256-GCM under `Mfa:SecretKey` (versioned format, so a key rotation can be added later). Ten single-use recovery codes are stored as salted SHA-256 hashes and shown once.
- **Sign-in in two steps.** When two-step is on, a correct password returns 202 with a challenge token (hashed, 10 minutes, at most 5 wrong codes); only a correct code starts a session. Wrong codes count towards the same lockout as wrong passwords.
- **Staff always.** A staff account without two-step verification gets an enrolment challenge instead of a session and must set it up first. Staff cannot turn it off.
- **Defence in depth.** Each session records whether it passed two-step verification. Tokens for sessions that did not never carry staff roles or permissions, so a staff role granted to someone already signed in takes effect only after they set up two-step verification.
- **Alerts.** Turning two-step on or off and using a recovery code each send a security email.

## Implementation notes (Phase 2, slice 2.6)

- **Device list.** `GET /me/sessions` lists the person's active sessions (this one first) with a plain browser description ("Chrome on Android"), the last address used and when. One other device can be signed out (`DELETE /me/sessions/{id}`), or all but this one. The current device signs out with Sign out. Someone else's session answers 404, the same as an ended one.
- **Changing email needs the password and the new inbox.** `POST /me/email` checks the current password (wrong guesses count towards lockout) and emails a 24-hour link to the new address; the account keeps its address until the link is used. If the new address belongs to another account, that holder is warned instead and the requester sees the same answer.
- **Undo after a takeover.** Once a change is confirmed, the previous address gets a seven-day undo link. Undoing moves the account back, ends every session, withdraws pending change links and emails a password-reset link, because whoever made the change knew the password. This is the way back when an attacker changes the address, since resets then go to the new one.
- **Agreements history.** `GET /me/agreements` lists accepted versions; every published version stays readable at `/legal/{kind}/versions/{n}`.

## Implementation notes (Phase 2, slice 2.7)

- **Staff join by invitation only.** Staff with `staff.manage` invite by email with roles, department and job title. The emailed link (only its hash is stored; seven days; sending again replaces it) lets the person choose their own password. No password is ever generated or returned. The account is created already confirmed, and two-step verification is set up at the first sign-in, as for all staff.
- **Separation of duties** (`StaffAccessPolicy`): nobody changes their own roles, status or two-step verification; only a Super Admin gives or removes the Super Admin and Admin roles or acts on those accounts; staff roles go to staff members only; at most two Super Admins; nobody becomes a Super Admin by invitation. The API tells the console which actions the viewer may take on each account.
- **Changes apply at once.** Suspending an account, taking a role away and resetting two-step verification end the person's sessions immediately, rather than waiting for the access token to expire. Every such action is audited and recorded as a security event; the account holder is emailed about a two-step reset.
