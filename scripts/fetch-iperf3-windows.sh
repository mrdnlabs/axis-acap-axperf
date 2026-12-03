#!/usr/bin/env bash
# Download iperf3.exe + cygwin1.dll for the Windows companion script.
# Stages them into src/server/.  Idempotent.
#
# Source: https://github.com/userdocs/iperf3-static (3.22 release)

set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
DEST="$ROOT/src/server"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

VERSION="3.22"
URL="https://github.com/userdocs/iperf3-static/releases/download/${VERSION}/iperf3-amd64-win.zip"

# Pinned release-asset and extracted-file hashes; mismatches are fatal.
EXPECT_ZIP_SHA="16a0fcac24043b6ff869d3140cfa6fb6a9d9050d8c41ef1554ccd8bb206a9233"
EXPECT_IPERF_SHA="0c6247dee85c3579eb10177591f003c8494fd0cd5fcb3df6b7b327a0c385ddd9"
EXPECT_CYGWIN_SHA="d66788fce4ef1ce787fc1a83f2dd1e063e58bbf0d48ad93164ee195a983c035e"

echo ">> downloading iperf3 ${VERSION} for Windows"
curl --fail --location --retry 2 --connect-timeout 15 --max-time 120 -o "$TMP/iperf3-amd64-win.zip" "$URL"
[[ "$(sha256sum "$TMP/iperf3-amd64-win.zip" | awk '{print $1}')" == "$EXPECT_ZIP_SHA" ]] || { echo "ERROR: archive hash mismatch" >&2; exit 1; }
unzip -qo "$TMP/iperf3-amd64-win.zip" -d "$TMP"

mkdir -p "$DEST"

ACTUAL_IPERF_SHA="$(sha256sum "$TMP/iperf3.exe" | awk '{print $1}')"
ACTUAL_CYGWIN_SHA="$(sha256sum "$TMP/cygwin1.dll" | awk '{print $1}')"

if [[ "$ACTUAL_IPERF_SHA" != "$EXPECT_IPERF_SHA" ]]; then
    echo "ERROR: iperf3.exe sha256 mismatch (got $ACTUAL_IPERF_SHA)" >&2
    exit 1
fi
if [[ "$ACTUAL_CYGWIN_SHA" != "$EXPECT_CYGWIN_SHA" ]]; then
    echo "ERROR: cygwin1.dll sha256 mismatch (got $ACTUAL_CYGWIN_SHA)" >&2
    exit 1
fi

cp "$TMP/iperf3.exe"   "$DEST/iperf3.exe"
cp "$TMP/cygwin1.dll"  "$DEST/cygwin1.dll"

echo ">> staged:"
ls -la "$DEST/iperf3.exe" "$DEST/cygwin1.dll"
echo
echo "now: cd $DEST  &&  pwsh ./axperf-server.ps1 -Camera <ip> -Password <pw>"
