#!/usr/bin/env bash
# Download iperf3.exe + cygwin1.dll for the Windows companion script.
# Stages them into src/server/.  Idempotent.
#
# Source: https://github.com/userdocs/iperf3-static (3.21 release)

set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DEST="$ROOT/src/server"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

VERSION="${IPERF3_VERSION:-3.21}"
URL="https://github.com/userdocs/iperf3-static/releases/download/${VERSION}/iperf3-amd64-win.zip"

# Recorded SHA256s (3.21 release).  If you bump VERSION, update these.
EXPECT_IPERF_SHA="a355cfff5ad4830ba84737ddd745644add33efccc1466cfff6011279219550bd"
EXPECT_CYGWIN_SHA="0ab76b4724499df54b75b7fa701788f1e77425ce65c8bca0a9f2120598bb8a70"

echo ">> downloading iperf3 ${VERSION} for Windows"
curl -sL -o "$TMP/iperf3-amd64-win.zip" "$URL"
unzip -qo "$TMP/iperf3-amd64-win.zip" -d "$TMP"

mkdir -p "$DEST"

ACTUAL_IPERF_SHA="$(sha256sum "$TMP/iperf3.exe" | awk '{print $1}')"
ACTUAL_CYGWIN_SHA="$(sha256sum "$TMP/cygwin1.dll" | awk '{print $1}')"

if [[ "$ACTUAL_IPERF_SHA" != "$EXPECT_IPERF_SHA" ]]; then
    echo "WARN: iperf3.exe sha256 mismatch (got $ACTUAL_IPERF_SHA)" >&2
fi
if [[ "$ACTUAL_CYGWIN_SHA" != "$EXPECT_CYGWIN_SHA" ]]; then
    echo "WARN: cygwin1.dll sha256 mismatch (got $ACTUAL_CYGWIN_SHA)" >&2
fi

cp "$TMP/iperf3.exe"   "$DEST/iperf3.exe"
cp "$TMP/cygwin1.dll"  "$DEST/cygwin1.dll"

echo ">> staged:"
ls -la "$DEST/iperf3.exe" "$DEST/cygwin1.dll"
echo
echo "now: cd $DEST  &&  pwsh ./axperf-server.ps1 -Camera <ip> -Password <pw>"
