#!/usr/bin/env bash
# Deploy one component (api or web) of one environment to a given image tag.
#   deploy.sh <production|staging> <api|web> <tag>
# Run on the VPS from /srv/phronesis/deploy (CI calls it over SSH). Steps:
#   1. record the current tag (for rollback), 2. pull the new image, 3. for the API, run migrations
#   as a separate one-off container, 4. restart the component, 5. wait for it to be healthy,
#   6. on failure, put the previous tag back and restart it.
# Rollback by hand: deploy.sh <environment> <component> "$(cat state/<environment>.<component>.previous)"
set -euo pipefail

environment="${1:?environment: production|staging}"
component="${2:?component: api|web}"
tag="${3:?image tag}"

case "$environment" in
  production) compose_file=docker-compose.prod.yml; env_file=.env.production ;;
  staging) compose_file=docker-compose.staging.yml; env_file=.env.staging ;;
  *) echo "Unknown environment: $environment" >&2; exit 2 ;;
esac
case "$component" in
  api) tag_var=API_TAG ;;
  web) tag_var=WEB_TAG ;;
  *) echo "Unknown component: $component" >&2; exit 2 ;;
esac
[[ "$tag" =~ ^[A-Za-z0-9._-]{1,128}$ ]] || { echo "Invalid tag: $tag" >&2; exit 2; }

cd "$(dirname "$0")/.."
mkdir -p state
state="state/${environment}.tags"
touch "$state"
chmod 600 "$state"

set_tag() { # set_tag VAR value
  grep -v "^$1=" "$state" > "$state.tmp" || true
  echo "$1=$2" >> "$state.tmp"
  mv "$state.tmp" "$state"
}
compose() { docker compose -f "$compose_file" --env-file "$env_file" --env-file "$state" "$@"; }

previous="$(grep "^${tag_var}=" "$state" | cut -d= -f2- || true)"
# The other component must have a tag too; on the very first deploy, reuse this one.
for var in API_TAG WEB_TAG; do grep -q "^${var}=" "$state" || set_tag "$var" "$tag"; done

set_tag "$tag_var" "$tag"
echo "Deploying $component $tag to $environment (previous: ${previous:-none})"

if ! compose pull "$component"; then
  [[ -n "$previous" ]] && set_tag "$tag_var" "$previous"
  echo "Pull failed; nothing changed." >&2
  exit 1
fi

if [[ "$environment" == production ]]; then
  # The production project owns the shared PostgreSQL and Caddy. No-op when they are already running.
  compose up -d --wait postgres caddy
fi

if [[ "$component" == api ]]; then
  # Forward-only migrations, reviewed in the PR. The app never migrates itself on start.
  compose run --rm --no-deps api migrate
  # Reference data (roles, permissions, module flags) follows the code. Idempotent; demo data never runs in Production.
  compose run --rm --no-deps api seed
fi

compose up -d --no-deps "$component"

# Read DOMAIN only (do not source the file: values such as bcrypt hashes contain '$').
domain="$(grep -E '^DOMAIN=' "$env_file" | head -1 | cut -d= -f2- | sed -E "s/[[:space:]]+#.*$//; s/^['\"]//; s/['\"]$//")"
[[ -n "$domain" ]] || { echo "DOMAIN is not set in $env_file" >&2; exit 1; }
if [[ "$environment" == production ]]; then host="$domain"; else host="staging.$domain"; fi
if [[ "$component" == api ]]; then url="https://api.${host}/health/ready"; else url="https://${host}/"; fi

healthy=false
for _ in $(seq 1 30); do
  # Staging web is behind basic auth: any HTTP answer (incl. 401) means the app is serving.
  code="$(curl -s -o /dev/null -w '%{http_code}' --max-time 5 "$url" || true)"
  if [[ "$code" == 200 || ( "$environment" == staging && "$component" == web && "$code" == 401 ) ]]; then
    healthy=true; break
  fi
  sleep 5
done

if [[ "$healthy" != true ]]; then
  echo "Health check failed for $url" >&2
  if [[ -n "$previous" ]]; then
    echo "Rolling back $component to $previous" >&2
    set_tag "$tag_var" "$previous"
    compose up -d --no-deps "$component"
  fi
  exit 1
fi

[[ -n "$previous" && "$previous" != "$tag" ]] && echo "$previous" > "state/${environment}.${component}.previous"
echo "$(date -u +%FT%TZ) $environment $component $tag" >> state/deploy.log
echo "Deployed $component $tag to $environment."
