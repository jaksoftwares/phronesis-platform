# Deploy, rollback and first-time server setup

**Audience:** the repository owner and whoever operates the VPS.
**Server:** Hostinger KVM 2, Ubuntu 24.04 LTS (D-007). **Layout:** [target architecture §3](../plan/target-architecture.md#3-deployment-on-hostinger-kvm-2).

## How releases flow

| Owner action | What happens |
|---|---|
| Push to `dev` | CI only: build, tests, vulnerability check, release hygiene, image build (not pushed) |
| Push to `test` | CI, then the image `ghcr.io/<owner>/phronesis-api:sha-<commit>` is pushed and **deployed to staging** |
| Push a tag `vX.Y.Z` on `main` | Image `…:vX.Y.Z` is pushed; **production deploy waits for approval** in the GitHub `production` environment |

Deploy jobs are switched off until the repository variable `DEPLOY_ENABLED` is `true`. Set it once the server below is ready.

Every deploy runs [`deploy/scripts/deploy.sh`](../../deploy/scripts/deploy.sh) on the server. It records the current tag, pulls the new image, runs `migrate` as a one-off container, restarts the API and waits for `/health/ready`. If the health check fails, it **rolls back automatically** to the previous tag.

The API prepares statements it runs often (`Max Auto Prepare` in the connection string; it halved the database's work in the load test). While `migrate` runs, the old API is still serving. Adding tables or columns is harmless to it, but a migration that drops or changes the type of a column the old API reads can fail its requests for the few seconds until it restarts. Ship such a change in two releases: first stop reading the column, then remove it.

## First-time server setup (once)

1. **DNS (O-10).** Point A (and AAAA, if the server has IPv6) records for the domain at the VPS: `@`, `www`, `api`, `staging`, `api.staging`.
2. **Provision.** Run this from a machine with the repository:
   ```bash
   scp -r deploy root@<vps-ip>:/root/phronesis-deploy
   ssh root@<vps-ip> bash /root/phronesis-deploy/scripts/provision.sh deploy "$(cat ~/.ssh/id_ed25519.pub)"
   ```
   The script sets up SSH keys only (no root or password login), ufw (22, 80, 443), fail2ban, unattended upgrades, Docker, `/srv/phronesis/deploy` and the nightly backup timer. From now on, log in as `deploy`.
3. **Secrets.** Do this on the server, in `/srv/phronesis/deploy`. Store every value in the owner's password manager as well.
   ```bash
   cp compose.env.example .env.production && cp compose.env.example .env.staging
   cp api.env.example api.production.env && cp api.env.example api.staging.env
   chmod 600 .env.* api.*.env
   ```
   Fill them in (`openssl rand -base64 32` for passwords, `openssl rand -base64 48` for signing keys; **use different keys for staging and production**). In `api.staging.env`, set:
   - `Web__BaseUrl=https://staging.<domain>` and `Cors__AllowedOrigins__0=https://staging.<domain>`
   - `Auth__Jwt__Issuer=https://api.staging.<domain>`
   - `Api__ExposeDocs=true` (optional)
4. **Registry login.** Create a GitHub fine-grained token with `read:packages`, then run `docker login ghcr.io -u <github-user>`.
5. **GitHub configuration** (repository settings):
   - Secrets: `VPS_HOST`, `VPS_USER` (`deploy`), `VPS_SSH_KEY` (a dedicated deploy key, not your personal key; add its public half to `~deploy/.ssh/authorized_keys`), `VPS_KNOWN_HOSTS` (output of `ssh-keyscan <vps-host>`).
   - Environments: `staging` (no reviewers) and `production` (required reviewer: the owner).
   - Branch protection on `dev`, `test` and `main`: require the *Backend CI* checks; only the owner can push.
   - Variable: `DEPLOY_ENABLED=true`.
6. **First production start.** The web image comes from the `phronesis-web` repository; deploy it the same way, with component `web`.
   ```bash
   cd /srv/phronesis/deploy
   scripts/deploy.sh production api v0.1.0     # also starts the shared PostgreSQL and Caddy
   scripts/deploy.sh production web v0.1.0
   ```
   Start staging only after production, because it joins production's networks and PostgreSQL.
   Each API deploy runs `migrate` and then `seed` (roles, permissions and module flags follow the code).
6. **First Super Admin (once per environment).** Run on the server. The password is read from standard input, so it never appears in shell history or the process list. Type it, then press Enter and Ctrl-D:
   ```bash
   docker compose -f docker-compose.prod.yml --env-file .env.production --env-file state/production.tags run --rm --no-deps -T api create-super-admin owner@<domain> "Owner Name"
   ```
   It refuses to run once any Super Admin exists; further staff are invited from the Staff Console. Use a different person or address on staging.
8. **Backups.** Create `backup.env` (see the header of [`backup.sh`](../../deploy/scripts/backup.sh)), then run `systemctl start phronesis-backup.service` once and check it succeeded. Then do the first restore drill ([backup-restore.md](backup-restore.md)).

## Manual deploy

```bash
ssh deploy@<vps>
cd /srv/phronesis/deploy
scripts/deploy.sh staging api sha-1a2b3c4
scripts/deploy.sh production api v1.4.0
```

## Rollback

| Situation | Action |
|---|---|
| New release unhealthy right after deploy | Nothing to do: `deploy.sh` has already put the previous tag back. Check `state/deploy.log` |
| Problem found later | `scripts/deploy.sh production api "$(cat state/production.api.previous)"` |
| A migration must be reversed | Migrations are forward-only. Ship a new forward migration that undoes the change, using the rollback notes in that release's PR. Never edit an applied migration |
| Data damaged | Restore from backup: [backup-restore.md](backup-restore.md) |

The image tag in use is always in `state/<environment>.tags`. The history of deploys is in `state/deploy.log`.

## Staging

- Web is behind basic auth; neither host is indexed (`X-Robots-Tag: noindex`).
- Uses its own database (`phronesis_staging`), its own files volume and its own signing key.
- **Never copy production data into staging,** except in the monthly restore drill, after which staging is reseeded.
- Stop it to free memory: `docker compose -f docker-compose.staging.yml --env-file .env.staging --env-file state/staging.tags stop`.
