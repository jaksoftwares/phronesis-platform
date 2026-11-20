#!/usr/bin/env bash
# Release hygiene (plan §3.5, P1.4.4): shipped backend code must not contain unfinished work.
# Scans src/ only (tests, docs and legacy/ are exempt). Exits non-zero with every violation listed.
# A line can be exempted only with a trailing `// hygiene-allow: <reason>` comment, which is reviewed in the PR.
set -uo pipefail

cd "$(dirname "$0")/.."
status=0

check() { # check <description> <extended-regex> [grep options…]
  local description="$1" pattern="$2"
  shift 2
  local hits
  hits="$(grep -rnIE "$@" --include='*.cs' --include='*.razor' --include='*.json' --include='*.cshtml' \
    "$pattern" src | grep -v 'hygiene-allow:' || true)"
  if [[ -n "$hits" ]]; then
    echo "✗ $description"
    echo "$hits" | sed 's/^/    /'
    status=1
  else
    echo "✓ $description"
  fi
}

check "No placeholder copy" '(coming soon|lorem ipsum|under construction|\bTBD\b|\bTODO\b|\bFIXME\b)' -i
check "No unimplemented endpoints or members" '(NotImplementedException|Status501NotImplemented|StatusCodes\.Status501)'
check "No mock, fake or stub types in shipped code" '\b(class|record|interface)\s+\w*(Mock|Fake|Stub|Dummy)\w*'
check "No console output (use ILogger)" '\bConsole\.(Write|WriteLine|Error)\b'
check "No debugger breaks" '\bDebugger\.(Break|Launch)\b'
check "No hard-coded passwords" '(Password|Secret|SigningKey)\s*=\s*"[^"]{6,}"' -i

if [[ $status -ne 0 ]]; then
  echo
  echo "Release hygiene failed. Finish or remove the work above, or hide the module behind a feature flag (plan §3.5)."
fi
exit $status
