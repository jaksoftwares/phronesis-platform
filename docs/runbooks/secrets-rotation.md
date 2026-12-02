# Secrets rotation

Rotate a secret **immediately** if it may have leaked. Also rotate when someone with server or GitHub access leaves, and otherwise once a year.
All server secrets live in `/srv/phronesis/deploy` (mode 600). Update the owner's password manager in the same sitting.

| Secret | Where | Rotate by | Effect |
|---|---|---|---|
| JWT signing key | `api.<env>.env` → `Auth__Jwt__SigningKey` | `openssl rand -base64 48`, then `scripts/deploy.sh <env> api <current tag>` | Everyone in that environment is signed out (access tokens become invalid; refresh tokens survive from Phase 2 and issue new tokens) |
| MFA secret key | `api.<env>.env` → `Mfa__SecretKey` | Not rotatable in place yet: a new key makes every stored authenticator secret unreadable. Recovery codes keep working (they are hashed, not encrypted). Members can sign in with a recovery code, turn two-step off and set it up again; staff need an administrator to reset their two-step verification, which arrives with the Staff Console (Phase 2, slice 2.7). Until then, treat this key as one to protect, not rotate | Everyone with two-step verification must set it up again |
| Database role password | `.env.production` → `PROD_DB_PASSWORD` / `STAGING_DB_PASSWORD` | `ALTER ROLE phronesis_prod PASSWORD '…'` in psql, update the file, redeploy the API | API reconnects on restart |
| PostgreSQL superuser | `.env.production` → `POSTGRES_SUPERUSER_PASSWORD` | `ALTER ROLE postgres PASSWORD '…'`, update the file | None (used by backups and admin only) |
| SMTP credentials | `api.<env>.env` → `Email__Username` / `Email__Password` | Create the new credential at the provider, update, redeploy, then revoke the old one | No email gap if done in that order |
| Staging basic auth | `.env.production` → `STAGING_BASIC_AUTH_HASH` | `caddy hash-password`, update (single-quoted), `docker compose … up -d caddy` | Testers need the new password |
| restic password | `backup.env` → `RESTIC_PASSWORD` | `restic key add`, test with the new key, then `restic key remove <old>` | None; **keep the old key until the new one is tested** |
| Object-storage keys | `backup.env` | Create new keys at the provider, update, run a backup, then delete the old keys | None |
| GitHub deploy key | GitHub secret `VPS_SSH_KEY` + `~deploy/.ssh/authorized_keys` | New key pair; add the public half on the server, update the secret, remove the old line | None |
| GHCR token on the server | `docker login ghcr.io` | New fine-grained token (`read:packages`), log in again, revoke the old one | None |
| Sentry DSN / OTLP token | `api.<env>.env` | Regenerate at the provider, update, redeploy | None |
| Bunny Stream API key | `api.<env>.env` → `Video__BunnyStream__ApiKey` (with `Video__BunnyStream__LibraryId`) | Bunny dashboard › Stream › library › API: regenerate, update, redeploy | Uploads and status checks fail between regenerating and redeploying; playback is unaffected |
| Bunny Stream token key | `api.<env>.env` → `Video__BunnyStream__TokenKey` | Bunny dashboard › Stream › library › Security: regenerate, update, redeploy | Playback links issued before the switch stop working (they last 15 minutes anyway) |

After any rotation, check `/health/ready`, sign in once, and send one test email (for example a password reset to a staff account).

Record each rotation here: date, secret, reason, who did it.

| Date | Secret | Reason | By |
|---|---|---|---|
| | | | |
