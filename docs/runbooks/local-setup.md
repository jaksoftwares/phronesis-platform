# Local development setup

**Audience:** engineers working on the Phronesis API. **Time:** about 15 minutes the first time.

## Prerequisites

| Tool | Version | Check |
|---|---|---|
| .NET SDK | 10.0.200 or a later 10.0 feature band (pinned in `global.json`) | `dotnet --version` |
| Docker Desktop or Docker Engine with Compose v2 | Recent | `docker compose version` |
| Node.js (only for plan tooling) | 22+ | `node --version` |

## 1. Start PostgreSQL and Mailpit

```bash
docker compose -f deploy/docker-compose.dev.yml up -d --wait
```

| Service | Address |
|---|---|
| PostgreSQL 17 | `localhost:5440`, database/user `phronesis`, password `phronesis-dev` (local container only) |
| Mailpit SMTP | `localhost:1040` |
| Mailpit inbox | http://localhost:8040 (every email the API sends locally lands here) |

The ports are offset so they don't clash with other projects on the same machine.

## 2. Set the local token signing key (once)

The signing key is never committed. Store a random one in user-secrets:

```bash
dotnet user-secrets set "Auth:Jwt:SigningKey" "$(openssl rand -base64 48)" --project src/Phronesis.Api
```

Without it, the API stops at startup with `OptionsValidationException … SigningKey`. That is the fail-fast check doing its job.

Two-step verification also needs a key, which encrypts authenticator secrets at rest:

```bash
dotnet user-secrets set "Mfa:SecretKey" "$(openssl rand -base64 32)" --project src/Phronesis.Api
```

Lesson videos use Bunny Stream (D-028). Without its keys the API runs normally and video uploads answer
"video hosting isn't set up yet"; add them when the Bunny account is ready. In the Bunny dashboard open
Stream › your library: the **API** page has the library ID and API key; on **Security**, turn on embed token
authentication and copy the token authentication key.

```bash
dotnet user-secrets set "Video:BunnyStream:LibraryId" "<library id>" --project src/Phronesis.Api
dotnet user-secrets set "Video:BunnyStream:ApiKey" "<library API key>" --project src/Phronesis.Api
dotnet user-secrets set "Video:BunnyStream:TokenKey" "<token authentication key>" --project src/Phronesis.Api
```

## 3. Create the database schema

```bash
dotnet run --project src/Phronesis.Api -- migrate
dotnet run --project src/Phronesis.Api -- seed      # reference data, plus demo data in Development
```

The API never migrates itself on start; `migrate` is always an explicit step, locally and on servers.

Create a local Super Admin to sign in with (once). The password comes from standard input, never an argument:

```bash
read -rs PW && echo "$PW" | dotnet run --project src/Phronesis.Api -- create-super-admin you@phronesis.local "Your Name"; unset PW
```

Then run the web app (`phronesis-web`, `npm run dev`) and sign in at http://localhost:3000/login.

Sign-up (`/register`) stays hidden until two things are true, locally as on servers:

1. The terms of use and the privacy notice are published (`POST /api/v1/admin/legal-documents` as Super Admin; use sample text locally, never real legal text you haven't been given).
2. The `registration` module is released (`PUT /api/v1/admin/feature-flags/registration` with `{ "enabled": true }`).

Confirmation emails land in Mailpit at http://localhost:8040.

## 4. Run the API

```bash
dotnet run --project src/Phronesis.Api
```

| URL | What |
|---|---|
| http://localhost:5145/health/live | Process is up |
| http://localhost:5145/health/ready | PostgreSQL, storage and jobs are usable |
| http://localhost:5145/scalar | Interactive API reference (Development and Staging only) |
| http://localhost:5145/openapi/v1.json | OpenAPI document |
| http://localhost:5145/admin/jobs | Hangfire dashboard (requires the `admin.jobs` permission) |

Uploaded files are stored under `.data/storage/` in the repository root (git-ignored).

## 5. Run the tests

```bash
dotnet test --solution Phronesis.slnx
```

Integration tests start their own throwaway PostgreSQL container (Testcontainers), so Docker must be running. They don't use the dev database.

If you change the API surface on purpose, refresh the committed snapshots (API contract and permission matrix) and commit the diff:

```bash
UPDATE_SNAPSHOTS=1 dotnet test --solution Phronesis.slnx    # PowerShell: $env:UPDATE_SNAPSHOTS=1; dotnet test --solution Phronesis.slnx
```

## 6. Add a migration

```bash
dotnet tool restore
dotnet ef migrations add <Name> --project src/Phronesis.Infrastructure --output-dir Persistence/Migrations
```

A test fails if the model changes without a migration. Migrations are forward-only. For a change that can't be undone automatically, describe the rollback in the PR.

## Checks before you push

```bash
dotnet build Phronesis.slnx -c Release      # warnings are errors
dotnet test --solution Phronesis.slnx
bash scripts/release-hygiene.sh             # no placeholders, mocks, 501s or console output in src/
node scripts/plan-progress.mjs              # if you ticked plan items
```

## Troubleshooting

| Symptom | Fix |
|---|---|
| `OptionsValidationException` naming a setting | The setting is missing or invalid; see `appsettings.Development.json` and step 2 |
| `/health/ready` is `Unhealthy` | `docker compose -f deploy/docker-compose.dev.yml ps`; check PostgreSQL is healthy and `migrate` has run |
| Port 5440 or 1040 already in use | Change the host port in `deploy/docker-compose.dev.yml` and the matching value in `appsettings.Development.json` |
| Tests hang at start | Docker isn't running (Testcontainers needs it) |
