#!/usr/bin/env bash
# Nightly backup of production: PostgreSQL (pg_dump custom format) and the private files volume,
# sent to encrypted off-box object storage with restic. Retention: 7 daily, 4 weekly, 6 monthly.
# Scheduled by the systemd timer installed by provision.sh. Requires /srv/phronesis/deploy/backup.env:
#   RESTIC_REPOSITORY=s3:https://<endpoint>/<bucket>/phronesis   (Backblaze B2, Cloudflare R2, …)
#   RESTIC_PASSWORD=<long random passphrase, also stored in the owner's password manager>
#   AWS_ACCESS_KEY_ID=…  AWS_SECRET_ACCESS_KEY=…
#   BACKUP_ALERT_URL=<optional: URL to POST to on failure, e.g. an uptime monitor heartbeat>
set -euo pipefail

cd "$(dirname "$0")/.."
# shellcheck source=/dev/null
source backup.env

stamp="$(date -u +%Y%m%dT%H%M%SZ)"
work="backups/$stamp"
mkdir -p "$work"
chmod 700 backups "$work"

fail() {
  echo "Backup failed: $1" >&2
  [[ -n "${BACKUP_ALERT_URL:-}" ]] && curl -fsS -m 10 -X POST -d "backup failed: $1" "${BACKUP_ALERT_URL}/fail" >/dev/null || true
  exit 1
}

restic() {
  docker run --rm -i \
    -e RESTIC_REPOSITORY -e RESTIC_PASSWORD -e AWS_ACCESS_KEY_ID -e AWS_SECRET_ACCESS_KEY \
    -v "$PWD/backups:/backups:ro" \
    -v phronesis-prod-files:/files:ro \
    -v restic-cache:/root/.cache/restic \
    restic/restic:0.18.0 "$@"
}

echo "Dumping database…"
docker compose -f docker-compose.prod.yml --env-file .env.production --env-file state/production.tags \
  exec -T postgres pg_dump -U postgres -Fc --no-owner phronesis_prod > "$work/phronesis_prod.dump" \
  || fail "pg_dump"
[[ -s "$work/phronesis_prod.dump" ]] || fail "empty dump"

# Initialise the repository on first use.
restic snapshots >/dev/null 2>&1 || restic init || fail "restic init"

echo "Uploading…"
restic backup --tag nightly --host phronesis-vps "/backups/$stamp" /files || fail "restic backup"
restic forget --tag nightly --keep-daily 7 --keep-weekly 4 --keep-monthly 6 --prune || fail "restic forget"
# Weekly integrity check of a sample of the stored data.
if [[ "$(date -u +%u)" == 7 ]]; then restic check --read-data-subset=5% || fail "restic check"; fi

# Keep only the latest local dump (fast restores); older ones are off-box.
find backups -mindepth 1 -maxdepth 1 -type d ! -name "$stamp" -exec rm -rf {} +

[[ -n "${BACKUP_ALERT_URL:-}" ]] && curl -fsS -m 10 "$BACKUP_ALERT_URL" >/dev/null || true
echo "Backup $stamp complete."
