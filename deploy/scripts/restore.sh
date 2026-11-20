#!/usr/bin/env bash
# Restore a backup snapshot into a target environment's database and files volume.
#   restore.sh <snapshot-id|latest> <staging|production>
# The monthly restore drill restores production backups into STAGING, then checks the app works
# (docs/runbooks/backup-restore.md). Restoring into production requires typing the environment name.
set -euo pipefail

snapshot="${1:?snapshot id or latest}"
target="${2:?target: staging|production}"

cd "$(dirname "$0")/.."
# shellcheck source=/dev/null
source backup.env

case "$target" in
  staging) db=phronesis_staging; owner=phronesis_staging; volume=phronesis-staging-files; compose_file=docker-compose.staging.yml; env_file=.env.staging ;;
  production) db=phronesis_prod; owner=phronesis_prod; volume=phronesis-prod-files; compose_file=docker-compose.prod.yml; env_file=.env.production ;;
  *) echo "Unknown target: $target" >&2; exit 2 ;;
esac

if [[ "$target" == production ]]; then
  read -r -p "This REPLACES production data. Type 'production' to continue: " answer
  [[ "$answer" == production ]] || { echo "Aborted."; exit 1; }
fi

restore_dir="$(mktemp -d)"
trap 'rm -rf "$restore_dir"' EXIT

echo "Fetching snapshot $snapshot…"
docker run --rm \
  -e RESTIC_REPOSITORY -e RESTIC_PASSWORD -e AWS_ACCESS_KEY_ID -e AWS_SECRET_ACCESS_KEY \
  -v "$restore_dir:/restore" -v restic-cache:/root/.cache/restic \
  restic/restic:0.18.0 restore "$snapshot" --target /restore

dump="$(find "$restore_dir/backups" -name phronesis_prod.dump | head -1)"
[[ -s "$dump" ]] || { echo "No database dump in snapshot." >&2; exit 1; }

prod() { docker compose -f docker-compose.prod.yml --env-file .env.production --env-file state/production.tags "$@"; }
app() { docker compose -f "$compose_file" --env-file "$env_file" --env-file "state/${target}.tags" "$@"; }

echo "Stopping $target API and web…"
app stop api web

echo "Restoring database into $db…"
prod exec -T postgres psql -U postgres -v ON_ERROR_STOP=1 -c "DROP DATABASE IF EXISTS ${db}_restoring;" -c "CREATE DATABASE ${db}_restoring OWNER ${owner};"
prod exec -T postgres pg_restore -U postgres --no-owner --role="$owner" -d "${db}_restoring" < "$dump"
prod exec -T postgres psql -U postgres -v ON_ERROR_STOP=1 \
  -c "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '${db}';" \
  -c "DROP DATABASE ${db};" \
  -c "ALTER DATABASE ${db}_restoring RENAME TO ${db};"

echo "Restoring files into $volume…"
docker run --rm -v "$volume:/target" -v "$restore_dir/files:/source:ro" alpine:3.22 \
  sh -c 'rm -rf /target/* && cp -a /source/. /target/ && chown -R 1654:1654 /target'

echo "Applying migrations and starting $target…"
app run --rm --no-deps api migrate
app up -d api web
echo "Restore of $snapshot into $target complete. Record the drill in docs/runbooks/backup-restore.md."
