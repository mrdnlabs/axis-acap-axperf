#!/usr/bin/env bash
# Deploy a built .eap to the target device using VAPIX upload.cgi.
#   ./scripts/deploy.sh                           # latest build, default target
#   ./scripts/deploy.sh build/Axperf_0_1_0_aarch64.eap
#   DEPLOY_TARGET=192.0.2.10 ./scripts/deploy.sh
#
# Reads .env.devices for target/user/pass.

set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
ENV_FILE="$ROOT/.env.devices"
[[ -f "$ENV_FILE" ]] || { echo "missing $ENV_FILE" >&2; exit 2; }
# shellcheck source=/dev/null
set -a; source "$ENV_FILE"; set +a

EAP="${1:-}"
if [[ -z "$EAP" ]]; then
    EAP="$(ls -t "$ROOT/build/"*.eap 2>/dev/null | head -1 || true)"
fi
[[ -f "$EAP" ]] || { echo "no .eap at: $EAP" >&2; exit 2; }

TARGET="${DEPLOY_TARGET:?set DEPLOY_TARGET}"
USER="${DEPLOY_USER:?set DEPLOY_USER}"
PASS="${DEPLOY_PASS:?set DEPLOY_PASS}"
PROTO="${DEPLOY_PROTO:-http}"

echo ">> uploading $(basename "$EAP") to $TARGET"
HTTP_CODE="$(curl -sk --anyauth -u "$USER:$PASS" \
    --max-time 60 \
    -F "file=@${EAP}" \
    -o /tmp/axperf-upload.txt \
    -w '%{http_code}' \
    "${PROTO}://${TARGET}/axis-cgi/applications/upload.cgi" || echo 000)"

echo ">> http $HTTP_CODE"
cat /tmp/axperf-upload.txt
echo

if [[ "$HTTP_CODE" != "200" ]]; then
    echo "ERROR: upload failed" >&2
    exit 4
fi

# After upload, ensure it's started.
echo ">> starting axperf"
curl -sk --anyauth -u "$USER:$PASS" \
    --max-time 15 \
    "${PROTO}://${TARGET}/axis-cgi/applications/control.cgi?action=start&package=axperf" \
    || true
echo

echo ">> done"
