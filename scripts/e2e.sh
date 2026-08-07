#!/usr/bin/env bash
# End-to-end test that mimics what axperf-server.ps1 does, but from bash.
# Runs three legs (TCP fwd, TCP rev, UDP) against the deployed ACAP,
# pulls the device-side result, and prints a summary.
#
# Useful for iterating on the ACAP without booting Windows.
#
#   ./scripts/e2e.sh                    # default: 5 s legs, 8M UDP
#   ./scripts/e2e.sh -t 15 -b 20M
#
# Requires iperf3 on $PATH (or pass -i /path/to/iperf3) and jq for summary.

set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
# shellcheck source=/dev/null
set -a; source "$ROOT/.env.devices"; set +a

DUR=5
BITRATE="8M"
PORT=5201
IPERF3="${IPERF3:-/tmp/iperf3-test/iperf3}"
[[ -x "$IPERF3" ]] || IPERF3="$(command -v iperf3 || true)"

while [[ $# -gt 0 ]]; do
    case "$1" in
        -t) DUR="$2";       shift 2 ;;
        -b) BITRATE="$2";   shift 2 ;;
        -p) PORT="$2";      shift 2 ;;
        -i) IPERF3="$2";    shift 2 ;;
        *)  echo "unknown arg: $1" >&2; exit 2 ;;
    esac
done

[[ -x "$IPERF3" ]] || { echo "iperf3 not found (set IPERF3 or -i)" >&2; exit 2; }

TARGET="${DEPLOY_TARGET:?}"
USER="${DEPLOY_USER:?}"
PASS="${DEPLOY_PASS:?}"
PROTO="${DEPLOY_PROTO:-https}"
API="${PROTO}://${TARGET}/local/axperf/api"

curl_api() {
    curl -sk --anyauth -u "$USER:$PASS" --max-time 30 "$@"
}

wait_state() {
    local want="$1"
    local timeout="${2:-30}"
    local deadline=$(( $(date +%s) + timeout ))
    while [[ $(date +%s) -lt $deadline ]]; do
        local state
        state="$(curl_api "$API/status" | sed 's/.*"state":"\([^"]*\)".*/\1/')"
        for w in $want; do
            if [[ "$state" == "$w" ]]; then echo "$state"; return 0; fi
        done
        sleep 0.5
    done
    echo "TIMEOUT" >&2
    return 1
}

run_leg() {
    local name="$1"; shift
    local extra=( "$@" )
    echo
    echo "--- leg: $name ---"
    echo "starting iperf3 server on device..."
    local accept
    accept="$(curl_api -X POST -H 'Content-Type: application/json' \
              -d "{\"port\":$PORT,\"duration_s\":$DUR}" "$API/run")"
    echo "  $accept"

    wait_state "running" 10 >/dev/null

    local raw
    raw="$("$IPERF3" -c "$TARGET" -p "$PORT" -t "$DUR" -J "${extra[@]}" 2>&1)" || true

    wait_state "done error aborted idle" $((DUR + 30)) >/dev/null

    # Pull the device side as well.
    local device
    device="$(curl_api "$API/result")"

    # Parse client throughput (best-effort; many fields are absent on TCP).
    # `|| true` swallows grep's exit=1 when a field doesn't exist on this leg.
    local mbps loss jit
    mbps="$( (echo "$raw" \
        | grep -m1 '"bits_per_second"' \
        | sed 's/.*"bits_per_second":[[:space:]]*\([0-9.]*\).*/\1/' \
        | awk '{printf "%.2f Mbps", $1/1e6}') || true)"
    loss="$( (echo "$raw" \
        | grep -m1 '"lost_percent"' \
        | sed 's/.*"lost_percent":[[:space:]]*\([0-9.-]*\).*/\1%/') || true)"
    jit="$( (echo "$raw" \
        | grep -m1 '"jitter_ms"' \
        | sed 's/.*"jitter_ms":[[:space:]]*\([0-9.]*\).*/\1 ms/') || true)"

    printf "  client: %s   loss=%s   jitter=%s\n" \
           "${mbps:-?}" "${loss:--}" "${jit:--}"

    local devstate
    devstate="$(echo "$device" \
        | sed 's/.*"state":"\([^"]*\)".*/\1/')"
    printf "  device state: %s\n" "$devstate"
}

echo "==== axperf e2e ===="
echo "target  : $TARGET"
echo "duration: ${DUR}s per leg"
echo "iperf3  : $IPERF3"

# 0. health
echo
curl_api "$API/health"; echo
curl_api "$API/version"; echo

# 1. TCP forward (camera receives)
run_leg "tcp_forward"

# 2. TCP reverse (camera sends)
run_leg "tcp_reverse" -R

# 3. UDP at bitrate
run_leg "udp_$BITRATE" -u -b "$BITRATE"

echo
echo "==== done ===="
