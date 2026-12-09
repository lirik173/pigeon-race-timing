#!/usr/bin/env bash
# End-to-end check of the real stack (docker compose: Postgres + app + live simulator):
#   1. build and start, wait until healthy, check the audit page is served at GET /;
#   2. `verify --generate` (clean delivery), `verify --generate --chaos` (shuffled, duplicated, a silent timer),
#      `verify --dir tests/scenarios` (all hand-written scenarios into ONE store);
#   3. `docker compose down` (keeps volumes), start again, and prove persistence: the results of the races
#      verified above must be byte-identical to the answers given before the restart.
# Exits non-zero on the first failure and always leaves the stack stopped (volumes kept).
# Works on a fresh and on a used volume: generation is deterministic and ingestion idempotent, so re-sent
# events are duplicates; the seeds below are reserved for this script so no other run sends different data
# under the same ids.
set -euo pipefail

APP_URL_HOST="${APP_URL_HOST:-http://localhost:8080}"
APP_URL_COMPOSE="http://app:8080"
SEED_CLEAN="${E2E_SEED_CLEAN:-6101}"
SEED_CHAOS="${E2E_SEED_CHAOS:-6102}"
CHAOS="${E2E_CHAOS:-6103}"
RACES="${E2E_RACES:-8}"
WAIT_TIMEOUT_SECONDS=180

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
HOST_ROOT="$(cd "$ROOT" && (pwd -W 2>/dev/null || pwd))"   # C:/... form under Git Bash for bind mounts
export MSYS_NO_PATHCONV=1                                  # keep /scenarios etc. unrewritten under Git Bash
cd "$ROOT"

WORK="$(mktemp -d)"
cleanup() {
  local code=$?
  if [ "$code" -ne 0 ]; then
    echo "!! e2e FAILED (exit $code); last app logs:"
    docker compose logs --no-color --tail 40 app || true
  fi
  echo "==> docker compose down (volumes kept)"
  docker compose down || true
  rm -rf "$WORK"
  exit "$code"
}
trap cleanup EXIT

step() { echo; echo "==> $*"; }

wait_healthy() {
  docker compose up -d --wait --wait-timeout "$WAIT_TIMEOUT_SECONDS" "$@"
  local deadline=$((SECONDS + WAIT_TIMEOUT_SECONDS))
  until curl -fsS "$APP_URL_HOST/health" >/dev/null 2>&1; do
    if [ "$SECONDS" -ge "$deadline" ]; then
      echo "app did not become healthy at $APP_URL_HOST/health within ${WAIT_TIMEOUT_SECONDS}s"
      return 1
    fi
    sleep 2
  done
  echo "healthy: $(curl -fsS "$APP_URL_HOST/health")"
}

verify() {
  # The simulator image is the verify CLI; it reaches the app over the compose network.
  docker compose run --rm --no-deps -T \
    -v "$HOST_ROOT/tests/scenarios:/scenarios:ro" \
    simulator verify --url "$APP_URL_COMPOSE" "$@"
}

snapshot() {
  local out="$1" race
  : >"$out"
  for race in "${PERSISTENCE_RACES[@]}"; do
    printf '%s ' "$race" >>"$out"
    curl -fsS "$APP_URL_HOST/races/$race/results" >>"$out"
    printf '\n' >>"$out"
  done
}

PERSISTENCE_RACES=(
  "g${SEED_CLEAN}-race-0001"
  "g${SEED_CLEAN}-race-$(printf '%04d' "$RACES")"
  "g${SEED_CHAOS}-race-0002"
  "ADV-14"
  "ADV-AMB-03-v2"
)

step "docker compose up -d --build (wait for healthy)"
wait_healthy --build

step "GET / serves the audit page"
curl -fsS "$APP_URL_HOST/" >"$WORK/index.html"   # shell redirect: a native curl.exe cannot see MSYS /tmp paths
grep -q '<title>Pigeon club' "$WORK/index.html"
echo "ok: $(wc -c <"$WORK/index.html") bytes of HTML"

step "verify --generate --seed $SEED_CLEAN --races $RACES"
verify --generate --seed "$SEED_CLEAN" --races "$RACES"

step "verify --generate --seed $SEED_CHAOS --races $RACES --chaos $CHAOS"
verify --generate --seed "$SEED_CHAOS" --races "$RACES" --chaos "$CHAOS"

step "verify --dir tests/scenarios (all files into one store)"
verify --dir /scenarios

step "snapshot results before restart"
snapshot "$WORK/before.txt"
cat "$WORK/before.txt"
if ! grep -q '"speed_m_per_min"' "$WORK/before.txt"; then
  echo "snapshot has no finished birds; persistence check would prove nothing"
  exit 1
fi

step "docker compose down (no -v) and up again"
docker compose down
wait_healthy

step "compare results after restart"
snapshot "$WORK/after.txt"
if ! diff -u "$WORK/before.txt" "$WORK/after.txt"; then
  echo "results changed across restart"
  exit 1
fi
echo "ok: ${#PERSISTENCE_RACES[@]} races answer identically after restart"

echo
echo "E2E PASSED"
