#!/usr/bin/env bash
# Smoke-test the deployed axperf ACAP via the reverse proxy.
# Useful for iteration loops: after deploy, run this to verify it's alive.

set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
# shellcheck source=/dev/null
set -a; source "$ROOT/.env.devices"; set +a

TARGET="${DEPLOY_TARGET:?}"
USER="${DEPLOY_USER:?}"
PASS="${DEPLOY_PASS:?}"
PROTO="${DEPLOY_PROTO:-http}"

BASE="${PROTO}://${TARGET}/local/axperf/api"

probe() {
    local path="$1"
    local body
    local code
    body="$(mktemp)"
    code="$(curl -sk --anyauth -u "$USER:$PASS" --max-time 10 \
            -o "$body" -w '%{http_code}' "${BASE}${path}" || echo 000)"
    printf '\n--- GET %s -> %s ---\n' "$path" "$code"
    cat "$body" | head -c 2000
    echo
    rm -f "$body"
    [[ "$code" =~ ^2 ]] || return 1
}

# Wait for the app to come up after install
for i in 1 2 3 4 5 6 7 8 9 10; do
    code="$(curl -sk --anyauth -u "$USER:$PASS" --max-time 5 \
        -o /dev/null -w '%{http_code}' "${BASE}/health" || echo 000)"
    [[ "$code" == "200" ]] && break
    echo "waiting for axperf to come up (attempt $i, code=$code)..."
    sleep 2
done

probe /health
probe /version
probe /nonexistent || true

echo
echo ">> smoke test passed"
