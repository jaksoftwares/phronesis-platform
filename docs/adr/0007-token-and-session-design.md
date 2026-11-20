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
