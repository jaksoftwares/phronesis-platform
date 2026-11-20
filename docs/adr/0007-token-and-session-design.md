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
