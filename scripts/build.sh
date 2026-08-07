#!/usr/bin/env bash
# Build the axperf ACAP for a given architecture.
#   ./scripts/build.sh                  # aarch64
#   ./scripts/build.sh aarch64
#   ./scripts/build.sh armv7hf
#
# Output: src/acap/<appname>_<version>_<arch>.eap copied to ./build/

set -euo pipefail

ARCH="${1:-aarch64}"
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
ACAP_DIR="$ROOT/src/acap"
BUILD_DIR="$ROOT/build"
IMAGE_TAG="axperf-${ARCH}:dev"

mkdir -p "$BUILD_DIR"

# Pick a docker we can actually reach.
DOCKER="${DOCKER:-}"
if [[ -z "$DOCKER" ]]; then
    if command -v docker >/dev/null 2>&1; then
        DOCKER=docker
    elif [[ -x /mnt/c/Program\ Files/Docker/Docker/resources/bin/docker.exe ]]; then
        DOCKER='/mnt/c/Program Files/Docker/Docker/resources/bin/docker.exe'
    else
        echo "ERROR: docker not found. Enable Docker Desktop WSL integration." >&2
        exit 2
    fi
fi

echo ">> building axperf for $ARCH using: $DOCKER"

cd "$ACAP_DIR"
"$DOCKER" build --build-arg ARCH="$ARCH" -t "$IMAGE_TAG" .

# Find the produced .eap inside the image and copy it out.
CID="$("$DOCKER" create "$IMAGE_TAG")"
trap '"$DOCKER" rm -f "$CID" >/dev/null 2>&1 || true' EXIT

# acap-build names files like Axperf_0_1_0_aarch64.eap (capitalized appName)
# We just glob.
"$DOCKER" cp "$CID:/opt/app/." "$BUILD_DIR/_extract/" >/dev/null
# Pick the .eap matching the requested architecture (the build dir may carry
# leftover .eaps from previous arch builds).
EAP="$(ls "$BUILD_DIR/_extract/"*_"${ARCH}".eap 2>/dev/null | head -1 || true)"
if [[ -z "$EAP" ]]; then
    echo "ERROR: no .eap matching arch=$ARCH produced. Available:" >&2
    ls "$BUILD_DIR/_extract/"*.eap 2>&1 >&2 || true
    exit 3
fi
cp "$EAP" "$BUILD_DIR/"
NAME="$(basename "$EAP")"
echo ">> built: $BUILD_DIR/$NAME"
echo "$BUILD_DIR/$NAME"
