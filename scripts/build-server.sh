#!/usr/bin/env bash
# Build axperf-server.exe — the .NET 8 single-file Windows companion.
#
# Steps:
#   1. Ensure both arch .eaps are built (aarch64, armv7hf).
#   2. Stage them + iperf3.exe + cygwin1.dll under src/server-net/Resources/.
#   3. dotnet publish → build/server-net/axperf-server.exe (~50 MB)
#
# Idempotent: re-running rebuilds only what changed.

set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
RES_BIN="$ROOT/src/server-net/Resources/iperf3-win"
RES_EAP="$ROOT/src/server-net/Resources/eap"

# 1. Build the camera-side .eaps for both architectures.
"$ROOT/scripts/build.sh" aarch64
"$ROOT/scripts/build.sh" armv7hf

# 2. Stage embedded resources.
mkdir -p "$RES_BIN" "$RES_EAP"

# iperf3.exe + cygwin1.dll (require src/server/ to have them, or use the fetch script).
if [[ ! -f "$ROOT/src/server/iperf3.exe" || ! -f "$ROOT/src/server/cygwin1.dll" ]]; then
    echo ">> staging iperf3.exe via scripts/fetch-iperf3-windows.sh"
    "$ROOT/scripts/fetch-iperf3-windows.sh"
fi
cp -u "$ROOT/src/server/iperf3.exe"  "$RES_BIN/iperf3.exe"
cp -u "$ROOT/src/server/cygwin1.dll" "$RES_BIN/cygwin1.dll"

# Latest .eap for each arch goes into Resources/eap with a stable name.
LATEST_AARCH64="$(ls -t "$ROOT/build/"axperf_*aarch64.eap 2>/dev/null | head -1 || true)"
LATEST_ARMV7HF="$(ls -t "$ROOT/build/"axperf_*armv7hf.eap 2>/dev/null | head -1 || true)"

if [[ -n "$LATEST_AARCH64" ]]; then
    cp -u "$LATEST_AARCH64" "$RES_EAP/axperf_aarch64.eap"
fi
if [[ -n "$LATEST_ARMV7HF" ]]; then
    cp -u "$LATEST_ARMV7HF" "$RES_EAP/axperf_armv7hf.eap"
fi

ls -la "$RES_BIN" "$RES_EAP"

# 3. dotnet publish (single-file, self-contained).
DOTNET="${DOTNET:-/mnt/c/Windows/System32/cmd.exe}"
echo ">> dotnet publish"
"$DOTNET" /c "cd /d C:\\20260428_AxisACAPPerformanceTesting\\src\\server-net && dotnet publish -c Release -o C:\\20260428_AxisACAPPerformanceTesting\\build\\server-net" \
    | tail -5

EXE="$ROOT/build/server-net/axperf-server.exe"
if [[ -f "$EXE" ]]; then
    echo
    echo ">> built: $EXE ($(du -h "$EXE" | awk '{print $1}'))"
else
    echo "ERROR: build did not produce $EXE" >&2
    exit 1
fi
